// The field task functions of the app's client layer (slice S1.70a Build items 1 to 5; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, -44, MOB-90, OFF-01, OFF-03, OFF-05, OFF-07,
// MUX-05, MUX-09, ONB-15; R-1230 to R-1239). It holds NO business rule (MOB-02): it reads the server's answers of S1.67a/b/c into what a screen shows, builds the commands the
// assignee may queue (`docs/runbooks/mobile-api.md` section 11), and keeps the person's last list and last opened tasks for viewing without a connection. Whether a move is
// allowed, whether a submission is complete and whether a task changed meanwhile are always the server's answer; the checks here only spare the person a round trip and the
// server checks again. S1.70b adds the location a task event sends and the evidence an action names (`taskEvidence.ts` keeps and uploads the files).
import type { ApiClient } from './client.ts';
import { inOrder } from './outbox.ts';
import type { EnqueueRequest, OutboxItem } from './outbox.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';
import { eventLocationView } from './taskEvidence.ts';
import type { EvidenceCount, EventLocationView } from './taskEvidence.ts';

const ROOT = '/api/hrm';

export const TASK_COMMANDS = {
  acknowledge: 'hrm.task.acknowledge',
  start: 'hrm.task.start',
  progress: 'hrm.task.progress',
  checkpoint: 'hrm.task.checkpoint',
  submit: 'hrm.task.submit',
  cannotPerform: 'hrm.task.cannot_perform',
  rework: 'hrm.task.rework',
} as const;
export type TaskCommandCode = (typeof TASK_COMMANDS)[keyof typeof TASK_COMMANDS];
const COMMAND_CODES: readonly string[] = Object.values(TASK_COMMANDS);

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

// ------------------------------------------------------------------ statuses (TFA-15, -22; MUX-05)
export const TASK_STATUSES = ['assigned', 'acknowledged', 'in_progress', 'on_hold', 'submitted', 'returned', 'completed', 'rejected', 'closed'] as const;
export type TaskStatus = (typeof TASK_STATUSES)[number];
/** The statuses in which the assignee still has work to do or to wait for (the server's `open` list plus the waiting-for-review ones). */
const ACTIVE: readonly string[] = ['assigned', 'acknowledged', 'in_progress', 'on_hold', 'returned', 'submitted'];

/** A task still with the person to do (a submitted one waits for somebody else). */
export const taskIsOpen = (status: string): boolean => status !== 'submitted' && ACTIVE.includes(status);

/** The chip of a task: its word and tone (text and a mark on the screen, never colour alone). Overdue is the server's derived flag, never a status. */
export function taskChip(status: string, overdue: boolean): { code: string; tone: Tone } {
  if (overdue && ACTIVE.includes(status) && status !== 'submitted') return { code: 'overdue', tone: 'bad' };
  switch (status) {
    case 'assigned':
      return { code: 'assigned', tone: 'info' };
    case 'acknowledged':
      return { code: 'acknowledged', tone: 'info' };
    case 'in_progress':
      return { code: 'in_progress', tone: 'wait' };
    case 'on_hold':
      return { code: 'on_hold', tone: 'info' };
    case 'submitted':
      return { code: 'submitted', tone: 'wait' };
    case 'returned':
      return { code: 'returned', tone: 'bad' };
    case 'completed':
      return { code: 'completed', tone: 'ok' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'closed':
      return { code: 'closed', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

// ------------------------------------------------------------------ the list (Build item 1)
export interface TaskRow {
  id: string;
  taskNo: string;
  typeCode: string | null;
  title: string;
  priority: string;
  status: string;
  overdue: boolean;
  startDate: string | null;
  /** The due instant (ISO), and the company's calendar day of it (the server works the day out in the company's zone). */
  dueAt: string | null;
  dueDate: string | null;
  blockedReason: string | null;
  reassignFlagged: boolean;
  rowVersion: number | null;
}

export interface TaskPage {
  total: number;
  limit: number;
  offset: number;
  items: TaskRow[];
}

export function readTaskRow(raw: unknown): TaskRow {
  const r = obj(raw);
  return {
    id: str(r.id) ?? '',
    taskNo: str(r.taskNo) ?? '',
    typeCode: str(r.typeCode),
    title: str(r.title) ?? '',
    priority: str(r.priority) ?? 'normal',
    status: str(r.status) ?? '',
    overdue: r.overdue === true,
    startDate: str(r.startDate),
    dueAt: str(r.dueAt),
    dueDate: str(r.dueDate),
    blockedReason: str(r.blockedReason),
    reassignFlagged: r.reassignFlagged === true,
    rowVersion: num(r.rowVersion),
  };
}

export function readTaskPage(raw: unknown): TaskPage {
  const p = obj(raw);
  const items = list(p.items).map(readTaskRow).filter((t) => t.id !== '');
  return { total: num(p.total) ?? items.length, limit: num(p.limit) ?? items.length, offset: num(p.offset) ?? 0, items };
}

export interface TaskFilter {
  status?: string;
  overdue?: boolean;
  search?: string;
  limit?: number;
  offset?: number;
}

function query(filter: TaskFilter): string {
  const parts: string[] = [];
  if (filter.status) parts.push(`status=${encodeURIComponent(filter.status)}`);
  if (filter.overdue) parts.push('overdue=true');
  if (filter.search?.trim()) parts.push(`search=${encodeURIComponent(filter.search.trim())}`);
  if (filter.limit !== undefined) parts.push(`limit=${filter.limit}`);
  if (filter.offset !== undefined) parts.push(`offset=${filter.offset}`);
  return parts.length > 0 ? `?${parts.join('&')}` : '';
}

/** The person's own tasks (the server's `GET /api/hrm/my/tasks`: only tasks the person is an active assignee of, drafts never). */
export async function fetchMyTasks(api: ApiClient, filter: TaskFilter = {}): Promise<TaskPage> {
  return readTaskPage((await api.json('GET', `${ROOT}/my/tasks${query({ limit: 200, ...filter })}`)).body);
}

/** The groups of the list (Build item 1): what is new, due today and overdue are worked out from the server's flags and the company's calendar day, never from the phone's clock. */
export type TaskBadge = 'new' | 'due_today' | 'overdue';

export function taskBadges(row: TaskRow, today: string | null): TaskBadge[] {
  const badges: TaskBadge[] = [];
  if (row.status === 'assigned') badges.push('new');
  const open = ACTIVE.includes(row.status) && row.status !== 'submitted';
  if (open && row.overdue) badges.push('overdue');
  else if (open && today !== null && row.dueDate === today) badges.push('due_today');
  return badges;
}

/** A search over the title and number on the phone's own list (the server does the same over its list; this one works without a connection). */
export function filterRows(rows: readonly TaskRow[], filter: { status?: string | null; overdue?: boolean; search?: string }): TaskRow[] {
  const needle = filter.search?.trim().toLowerCase() ?? '';
  return rows.filter((r) => (!filter.status || r.status === filter.status) && (!filter.overdue || r.overdue)
    && (needle === '' || r.title.toLowerCase().includes(needle) || r.taskNo.toLowerCase().includes(needle)));
}

/** The calendar of a month: the days of the month that have a task due, with the tasks of each, in the order given (a plain grouping of the server's `dueDate`). */
export function dueCalendar(rows: readonly TaskRow[], month: string): Map<string, TaskRow[]> {
  const days = new Map<string, TaskRow[]>();
  for (const r of rows) {
    if (!r.dueDate || !r.dueDate.startsWith(month)) continue;
    days.set(r.dueDate, [...(days.get(r.dueDate) ?? []), r]);
  }
  return new Map([...days.entries()].sort(([a], [b]) => a.localeCompare(b)));
}

// ------------------------------------------------------------------ one task (Build item 2)
export interface Checkpoint {
  id: string;
  sortOrder: number;
  title: string;
  required: boolean;
  /** The kinds of evidence the checkpoint asks for (`photo`, `document`, `signature`): shown, collected by S1.70b. */
  evidenceKinds: string[];
  completedAt: string | null;
  note: string | null;
}

export interface EvidenceRules {
  photos: number;
  documents: number;
  signature: boolean;
  summaryRequired: boolean;
  workMinutesRequired: boolean;
}

/** The assigned place of a task: a point and radius (the workplace, no person's position), or an attendance site the server judges by its boundaries (never sent to the phone). */
export type AssignedPlace = { kind: 'point'; latitude: number; longitude: number; radiusM: number | null } | { kind: 'site'; siteId: string };

export interface TaskDetail extends TaskRow {
  companyId: string | null;
  type: { code: string; name: Record<string, string> };
  description: string | null;
  instructions: string | null;
  deliverables: string | null;
  closureReason: string | null;
  expectedMinutes: number | null;
  checkpointsOrdered: boolean;
  checkpoints: Checkpoint[];
  evidenceRules: EvidenceRules;
  /** The events at which the task's type asks for a position (TFA-35, -37): the phone takes one at these events only, never otherwise and never in the background. */
  locationEvents: string[];
  /** What an event outside the assigned place does (`block`, `flag`: a reason is asked, `accept`) and the accuracy the type asks for (S1.67a's policy; the server judges). */
  locationPolicy: { outOfArea: string; accuracyThresholdM: number | null };
  assignedLocation: AssignedPlace | null;
  reworkCount: number;
  acknowledgedAt: string | null;
  startedAt: string | null;
  submittedAt: string | null;
  completedAt: string | null;
  /** The review (approvals inbox) of a submitted task. */
  reviewInstanceId: string | null;
  isGroup: boolean;
}

export function readTaskDetail(raw: unknown): TaskDetail {
  const p = obj(raw);
  const type = obj(p.type);
  const rules = obj(p.evidenceRules);
  const policy = obj(p.locationPolicy);
  const place = obj(p.assignedLocation);
  const lat = num(place.latitude);
  const lon = num(place.longitude);
  return {
    ...readTaskRow({ ...p, typeCode: str(type.code) ?? p.typeCode }),
    companyId: str(p.companyId),
    type: { code: str(type.code) ?? '', name: i18n(type.name) },
    description: str(p.description),
    instructions: str(p.instructions),
    deliverables: str(p.deliverables),
    closureReason: str(p.closureReason),
    expectedMinutes: num(p.expectedMinutes),
    checkpointsOrdered: p.checkpointsOrdered === true,
    checkpoints: list(p.checkpoints).map((c) => ({
      id: str(c.id) ?? '',
      sortOrder: num(c.sortOrder) ?? 0,
      title: str(c.title) ?? '',
      required: c.required === true,
      evidenceKinds: Array.isArray(c.evidenceKinds) ? c.evidenceKinds.filter((k): k is string => typeof k === 'string') : [],
      completedAt: str(c.completedAt),
      note: str(c.note),
    })).filter((c) => c.id !== '').sort((a, b) => a.sortOrder - b.sortOrder),
    evidenceRules: {
      photos: num(rules.photos) ?? 0,
      documents: num(rules.documents) ?? 0,
      signature: rules.signature === true,
      summaryRequired: rules.summaryRequired === true,
      workMinutesRequired: rules.workMinutesRequired === true,
    },
    locationEvents: Array.isArray(p.locationEvents) ? p.locationEvents.filter((e): e is string => typeof e === 'string') : [],
    locationPolicy: { outOfArea: str(policy.outOfArea) ?? 'flag', accuracyThresholdM: num(policy.accuracyThresholdM) },
    assignedLocation: lat !== null && lon !== null ? { kind: 'point', latitude: lat, longitude: lon, radiusM: num(place.radiusM) }
      : str(place.siteId) ? { kind: 'site', siteId: str(place.siteId) as string } : null,
    reworkCount: num(p.reworkCount) ?? 0,
    acknowledgedAt: str(p.acknowledgedAt),
    startedAt: str(p.startedAt),
    submittedAt: str(p.submittedAt),
    completedAt: str(p.completedAt),
    reviewInstanceId: str(p.reviewInstanceId),
    isGroup: p.isGroup === true,
  };
}

export async function fetchTaskDetail(api: ApiClient, id: string): Promise<TaskDetail> {
  return readTaskDetail((await api.json('GET', `${ROOT}/tasks/${encodeURIComponent(id)}`)).body);
}

// ------------------------------------------------------------------ the history (Build item 5, TFA-33)
export interface TaskHistoryEntry {
  id: string;
  /** `status`, `comment`, `progress`, `checkpoint`, `submission`, ... as the server records it. */
  kind: string;
  capturedAt: string;
  fromStatus: string | null;
  toStatus: string | null;
  reason: string | null;
  comment: string | null;
  workMinutes: number | null;
  fromPhone: boolean;
}

export function readTaskHistory(raw: unknown): TaskHistoryEntry[] {
  return list(obj(raw).items).map((a) => ({
    id: str(a.id) ?? '',
    kind: str(a.kind) ?? '',
    capturedAt: str(a.capturedAt) ?? '',
    fromStatus: str(a.fromStatus),
    toStatus: str(a.toStatus),
    reason: str(a.reason),
    comment: str(a.comment),
    workMinutes: num(a.workMinutes),
    fromPhone: a.fromPhone === true,
  })).filter((a) => a.id !== '');
}

export async function fetchTaskHistory(api: ApiClient, id: string): Promise<TaskHistoryEntry[]> {
  return readTaskHistory((await api.json('GET', `${ROOT}/tasks/${encodeURIComponent(id)}/history`)).body);
}

// ------------------------------------------------------------------ "cannot be performed" reasons (Build item 4, TFA-36)
export interface Blocker {
  code: string;
  label: Record<string, string>;
}

export async function fetchBlockers(api: ApiClient): Promise<Blocker[]> {
  return list(obj((await api.json('GET', `${ROOT}/task-blockers`)).body).items).flatMap((i) => {
    const code = str(i.code);
    return code ? [{ code, label: i18n(i.label) }] : [];
  });
}

// ------------------------------------------------------------------ the commands the person may queue (Build items 2 to 4)
const taskPath = (id: string, tail: string) => `${ROOT}/tasks/${encodeURIComponent(id)}/${tail}`;
/** The ordering group of a task's actions (review S1.70b M2): one task's queued chain is sent strictly in order, whatever fails for a moment. */
const taskGroup = (path: string) => `task:${/\/tasks\/([^/]+)\//.exec(path)?.[1] ?? ''}`;

/**
 * What S1.70b adds to an action: the `location` of the event (runbook section 11; only at the events the task's type names, built by `taskLocationBody`) and the phone's references of
 * the files the action carries (uploaded just before it is sent, `evidencePreparer`). The position is dropped from the phone's copy once the server answered; the verdict is kept.
 */
export interface ActionExtras {
  location?: Record<string, unknown> | null;
  evidence?: readonly string[];
}

function withExtras(request: EnqueueRequest, extras: ActionExtras): EnqueueRequest {
  const out: EnqueueRequest = { ...request, orderGroup: taskGroup(request.path) };
  if (extras.location) {
    out.body = { ...(request.body as Record<string, unknown>), location: extras.location };
    out.redactOnSettle = ['location'];
  }
  out.keepFromAnswer = ['location'];
  if (extras.evidence?.length) out.evidence = [...extras.evidence];
  return out;
}

export function acknowledgeRequest(taskId: string, capturedAt?: Date): EnqueueRequest {
  return { command: TASK_COMMANDS.acknowledge, path: taskPath(taskId, 'acknowledge'), body: {}, capturedAt, orderGroup: taskGroup(taskPath(taskId, 'acknowledge')) };
}

/** The start, with the position when the task's type takes one at the start (S1.70b). */
export function startRequest(taskId: string, capturedAt?: Date, extras: ActionExtras = {}): EnqueueRequest {
  return withExtras({ command: TASK_COMMANDS.start, path: taskPath(taskId, 'start'), body: {}, capturedAt }, extras);
}

export interface ProgressInput {
  comment?: string | null;
  workMinutes?: number | null;
  capturedAt?: Date;
}

export function progressGaps(input: ProgressInput): ('nothing' | 'minutes')[] {
  const gaps: ('nothing' | 'minutes')[] = [];
  const minutes = input.workMinutes;
  if (minutes !== null && minutes !== undefined && (!Number.isInteger(minutes) || minutes < 0 || minutes > 100_000)) gaps.push('minutes');
  if (!input.comment?.trim() && (minutes === null || minutes === undefined)) gaps.push('nothing');
  return gaps;
}

export function progressRequest(taskId: string, input: ProgressInput, extras: ActionExtras = {}): EnqueueRequest {
  const body: Record<string, unknown> = {};
  if (input.comment?.trim()) body.comment = input.comment.trim();
  if (input.workMinutes !== null && input.workMinutes !== undefined) body.workMinutes = input.workMinutes;
  return withExtras({ command: TASK_COMMANDS.progress, path: taskPath(taskId, 'progress'), body, capturedAt: input.capturedAt }, extras);
}

export function checkpointRequest(taskId: string, checkpointId: string, note?: string | null, capturedAt?: Date, extras: ActionExtras = {}): EnqueueRequest {
  const body: Record<string, unknown> = {};
  if (note?.trim()) body.note = note.trim();
  return withExtras({ command: TASK_COMMANDS.checkpoint, path: taskPath(taskId, `checkpoints/${encodeURIComponent(checkpointId)}/complete`), body, capturedAt }, extras);
}

export interface SubmitInput {
  summary?: string | null;
  workMinutes?: number | null;
  /** The recipient's typed name, with their signature (finding 5). */
  recipientName?: string | null;
  capturedAt?: Date;
}

/**
 * What a submission still lacks, found on the phone so the person is told before a round trip (TFA-19; the server checks again and a queued replay is checked the same way).
 * `checkpoints` counts the required ones not done, queued completions included. `have` counts the evidence the phone knows of (S1.70b: the files waiting on the phone and those the
 * server already holds for the task); a signature needs the recipient's typed name.
 */
export type SubmitGap = 'checkpoints' | 'summary' | 'work_minutes' | 'photos' | 'documents' | 'signature' | 'recipient_name';

export function submitGaps(task: Pick<TaskDetail, 'checkpoints' | 'evidenceRules'>, input: SubmitInput, queuedCheckpointIds: readonly string[] = [],
  have: EvidenceCount = { photos: 0, documents: 0, signature: false }): SubmitGap[] {
  const gaps: SubmitGap[] = [];
  const open = task.checkpoints.filter((c) => c.required && c.completedAt === null && !queuedCheckpointIds.includes(c.id));
  if (open.length > 0) gaps.push('checkpoints');
  if (task.evidenceRules.summaryRequired && !input.summary?.trim()) gaps.push('summary');
  if (task.evidenceRules.workMinutesRequired && (input.workMinutes === null || input.workMinutes === undefined)) gaps.push('work_minutes');
  if (have.photos < task.evidenceRules.photos) gaps.push('photos');
  if (have.documents < task.evidenceRules.documents) gaps.push('documents');
  if (task.evidenceRules.signature && !have.signature) gaps.push('signature');
  if (have.signature && !input.recipientName?.trim()) gaps.push('recipient_name');
  return gaps;
}

export function submitRequest(taskId: string, input: SubmitInput, extras: ActionExtras = {}): EnqueueRequest {
  const body: Record<string, unknown> = {};
  if (input.summary?.trim()) body.summary = input.summary.trim();
  if (input.workMinutes !== null && input.workMinutes !== undefined) body.workMinutes = input.workMinutes;
  if (input.recipientName?.trim()) body.recipientName = input.recipientName.trim().slice(0, 200);
  return withExtras({ command: TASK_COMMANDS.submit, path: taskPath(taskId, 'submit'), body, capturedAt: input.capturedAt }, extras);
}

export function cannotPerformRequest(taskId: string, blocker: string, comment: string, capturedAt?: Date): EnqueueRequest {
  return { command: TASK_COMMANDS.cannotPerform, path: taskPath(taskId, 'cannot-perform'), body: { blocker, comment: comment.trim() }, capturedAt, orderGroup: taskGroup(taskPath(taskId, 'cannot-perform')) };
}

export function reworkRequest(taskId: string, comment: string, capturedAt?: Date): EnqueueRequest {
  const body: Record<string, unknown> = {};
  if (comment.trim()) body.comment = comment.trim();
  return { command: TASK_COMMANDS.rework, path: taskPath(taskId, 'rework'), body, capturedAt, orderGroup: taskGroup(taskPath(taskId, 'rework')) };
}

// ------------------------------------------------------------------ what is waiting on this phone (OFF-05, OFF-07)
/** The task an outbox item belongs to (from its path), or null when it is not a task command. */
export function taskIdOf(item: Pick<OutboxItem, 'command' | 'path'>): string | null {
  if (!COMMAND_CODES.includes(item.command)) return null;
  return /\/tasks\/([0-9a-f-]{36})\//i.exec(item.path)?.[1] ?? null;
}

export type QueuedState = 'waiting' | 'sending' | 'accepted' | 'refused' | 'changed';

export interface QueuedView {
  key: string;
  command: TaskCommandCode;
  taskId: string;
  state: QueuedState;
  tone: Tone;
  capturedAt: string;
  /** The checkpoint a queued completion is for. */
  checkpointId: string | null;
  /** The stable code of a refusal or of the last failure, for the plain words. */
  reason: string | null;
  failing: boolean;
  /** For a task changed while the person was away (`conflict_task_changed`, S1.67a): the server's current status and whether the person's text was kept as a comment. */
  changed: { status: string | null; closureReason: string | null; keptAsComment: boolean } | null;
  /** The person's own words in the action (a comment, a reason), so they are never lost on a conflict (kept as a draft). */
  text: string | null;
  /** The location of the event: waiting to be validated, or the server's verdict (S1.70b, item 9). */
  location: EventLocationView;
  /** The files the action carries (OFF-05 per photograph: they are sent with it). */
  evidence: number;
}

export const TASK_CHANGED = 'errors.hrm.task.changed';

export function queuedView(item: OutboxItem, failureNoticeAfter = 3): QueuedView | null {
  const taskId = taskIdOf(item);
  if (!taskId) return null;
  const body = obj(item.body);
  const detail = obj(item.detail);
  const changed = item.reason === TASK_CHANGED;
  let state: QueuedState;
  switch (item.state) {
    case 'captured':
      state = 'waiting';
      break;
    case 'uploading':
      state = 'sending';
      break;
    case 'accepted':
      state = 'accepted';
      break;
    default:
      state = changed ? 'changed' : 'refused';
  }
  const tone: Tone = { waiting: 'wait', sending: 'wait', accepted: 'ok', refused: 'bad', changed: 'bad' }[state] as Tone;
  return {
    key: item.key,
    command: item.command as TaskCommandCode,
    taskId,
    state,
    tone,
    capturedAt: item.capturedAt,
    checkpointId: /\/checkpoints\/([0-9a-f-]{36})\//i.exec(item.path)?.[1] ?? null,
    reason: item.reason,
    failing: item.state === 'captured' && item.failures >= failureNoticeAfter,
    changed: state === 'changed'
      ? { status: str(detail.status), closureReason: str(detail.closureReason), keptAsComment: detail.keptAsComment === true }
      : null,
    text: str(body.comment) ?? str(body.summary) ?? str(body.note),
    location: eventLocationView(item),
    evidence: item.evidence.length,
  };
}

/** The task commands on this phone, oldest first, as the person sees them (optionally of one task). */
export function queuedTaskItems(items: readonly OutboxItem[], taskId?: string, failureNoticeAfter = 3): QueuedView[] {
  return [...items].sort(inOrder).flatMap((i) => {
    const v = queuedView(i, failureNoticeAfter);
    return v && (taskId === undefined || v.taskId === taskId) ? [v] : [];
  });
}

/**
 * The status a task will have when the queued actions arrive, for showing "acknowledged (waiting to send)" beside the server's status. Only a hint, never a decision: the server's
 * status is the truth and replaces it as soon as it answers. A command that is refused or changed is not applied.
 */
export function expectedStatus(status: string, queued: readonly QueuedView[]): string {
  let current = status;
  for (const q of queued) {
    if (q.state !== 'waiting' && q.state !== 'sending') continue;
    if (q.command === TASK_COMMANDS.acknowledge && current === 'assigned') current = 'acknowledged';
    else if (q.command === TASK_COMMANDS.start && current === 'acknowledged') current = 'in_progress';
    else if (q.command === TASK_COMMANDS.rework && current === 'returned') current = 'in_progress';
    else if (q.command === TASK_COMMANDS.submit && current === 'in_progress') current = 'submitted';
  }
  return current;
}

/** What the person may still do on a task, from the status as it will be (the server decides and refuses anything else; this only decides which buttons to show). */
export type TaskAction = 'acknowledge' | 'start' | 'progress' | 'checkpoint' | 'submit' | 'cannot_perform' | 'rework';

export function actionsFor(status: string): TaskAction[] {
  switch (status) {
    case 'assigned':
      return ['acknowledge', 'cannot_perform'];
    case 'acknowledged':
      return ['start', 'cannot_perform'];
    case 'in_progress':
      return ['progress', 'checkpoint', 'submit', 'cannot_perform'];
    case 'returned':
      return ['rework'];
    default:
      return [];
  }
}

// ------------------------------------------------------------------ plain-language codes (MUX-08)
/**
 * The text key of a refusal or failure code, under `tf.reason.*` in the app's catalogue. A server code (`errors.hrm.task.transition_not_allowed`) keeps the part after
 * `errors.hrm.task.`; unknown codes fall back to the generic text, never to the raw code.
 */
export function taskReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.hrm.task.not_an_assignee': 'not_an_assignee',
    'errors.hrm.checklists.action_not_done': 'form_first',
    'errors.hrm.task.transition_not_allowed': 'transition_not_allowed',
    'errors.hrm.task.actor_not_allowed': 'forbidden',
    'errors.hrm.task.reason_required': 'reason_required',
    'errors.hrm.task.comment_required': 'comment_required',
    'errors.hrm.task.dependency_open': 'dependency_open',
    'errors.hrm.task.checkpoint_out_of_order': 'checkpoint_out_of_order',
    'errors.hrm.task.checkpoint_done': 'checkpoint_done',
    'errors.hrm.task.evidence_file_invalid': 'evidence_file_invalid',
    'errors.hrm.task.recipient_name_required': 'recipient_name_required',
    'errors.hrm.task.blocker_invalid': 'blocker_invalid',
    'errors.hrm.task.submission_incomplete': 'submission_incomplete',
    'errors.hrm.task.location.required': 'location_required',
    'errors.hrm.task.location.outside': 'location_outside',
    'errors.hrm.task.location.reason_required': 'location_reason_required',
    'errors.hrm.task.location.phone_only': 'location_phone_only',
    'errors.hrm.task.location.not_captured_for_event': 'location_required',
    'errors.hrm.location.notice_not_acknowledged': 'notice',
    'errors.hrm.location.notice_missing': 'notice_missing',
    'errors.hrm.location.position_invalid': 'location_invalid',
    'errors.hrm.location.accuracy_invalid': 'location_invalid',
    'errors.client.evidence_missing': 'evidence_missing',
    'errors.sync.upload.too_large': 'evidence_too_large',
    'errors.sync.upload.checksum_mismatch': 'evidence_damaged',
    'errors.sync.upload.too_many_open': 'evidence_busy',
    'errors.document.invalid': 'evidence_file_invalid',
    'errors.document.type_not_allowed': 'evidence_file_invalid',
    'errors.document.too_large': 'evidence_too_large',
    'errors.document.empty': 'evidence_file_invalid',
    'errors.document.storage_full': 'evidence_busy',
    [TASK_CHANGED]: 'changed',
    'errors.data.concurrency': 'changed',
    'errors.client.offline': 'offline',
    'errors.client.unknown': 'generic',
    'errors.http.404': 'not_found',
    'errors.data.not_found': 'not_found',
    // A phone keeps only the title and receipt of a refusal (review S1.68 M1), so a refused field arrives as the general code.
    'errors.data.invalid_request': 'invalid',
    'errors.http.403': 'forbidden',
  };
  return known[code] ?? 'generic';
}

// ------------------------------------------------------------------ the phone's copy of the list and of opened tasks (Build item 1, OFF-01)
/**
 * The last list and the last opened tasks, kept in the encrypted store for reading without a connection. Instructions and checkpoints are the company's own text; nothing here
 * is a position or a file. A task the server no longer lists is dropped from the copy at the next list. Nothing in the copy is a decision: it is replaced by the server's answer
 * whenever there is one, and shown with the time it was taken.
 */
export class TaskCache {
  static readonly listKey = 'hrm.tasks.list';
  static readonly taskKey = 'hrm.tasks.task.';
  static readonly blockerKey = 'hrm.tasks.blockers';

  constructor(private readonly kv: KeyValueStore, private readonly keep = 100) {}

  async putList(rows: readonly TaskRow[], at: Date): Promise<void> {
    const old = await this.ids();
    const kept = rows.slice(0, this.keep);
    const keptIds = new Set(kept.map((r) => r.id));
    for (const id of old) if (!keptIds.has(id)) await this.kv.remove(TaskCache.taskKey + id);
    await this.kv.set(TaskCache.listKey, JSON.stringify({ at: at.toISOString(), items: kept }));
  }

  async list(): Promise<{ at: string; items: TaskRow[] } | null> {
    const raw = await this.kv.get(TaskCache.listKey);
    if (!raw) return null;
    try {
      const p = obj(JSON.parse(raw));
      return { at: str(p.at) ?? '', items: list(p.items).map(readTaskRow).filter((t) => t.id !== '') };
    } catch {
      return null;
    }
  }

  private async ids(): Promise<string[]> {
    return ((await this.list())?.items ?? []).map((r) => r.id);
  }

  /** Keeps an opened task only while it is on the phone's list (a task taken off the person is not kept). */
  async putTask(task: TaskDetail, at: Date): Promise<void> {
    if (!(await this.ids()).includes(task.id)) return;
    await this.kv.set(TaskCache.taskKey + task.id, JSON.stringify({ at: at.toISOString(), task }));
  }

  async task(id: string): Promise<{ at: string; task: TaskDetail } | null> {
    if (!/^[0-9a-f-]{36}$/i.test(id)) return null;
    const raw = await this.kv.get(TaskCache.taskKey + id);
    if (!raw) return null;
    try {
      const p = obj(JSON.parse(raw));
      const task = readTaskDetail(p.task);
      return task.id === id ? { at: str(p.at) ?? '', task } : null;
    } catch {
      return null;
    }
  }

  /** The reasons for "cannot be performed", kept so the form works without a connection (they are the company's option list). */
  async putBlockers(items: readonly Blocker[]): Promise<void> {
    await this.kv.set(TaskCache.blockerKey, JSON.stringify(items));
  }

  async blockers(): Promise<Blocker[]> {
    const raw = await this.kv.get(TaskCache.blockerKey);
    if (!raw) return [];
    try {
      const parsed = JSON.parse(raw) as unknown;
      return list(parsed).flatMap((i) => { const code = str(i.code); return code ? [{ code, label: i18n(i.label) }] : []; });
    } catch {
      return [];
    }
  }

  async clear(): Promise<void> {
    for (const id of await this.ids()) await this.kv.remove(TaskCache.taskKey + id);
    await this.kv.remove(TaskCache.listKey);
    await this.kv.remove(TaskCache.blockerKey);
  }
}

// ------------------------------------------------------------------ the exit checklist ("Handover and clearance", ONB-15)
const CHECKLIST = `${ROOT}/checklist-tasks`;

export interface ClearanceTask {
  id: string;
  title: Record<string, string>;
  status: string;
  dueDate: string | null;
  overdue: boolean;
  isClearance: boolean;
  unclaimed: boolean;
  mine: boolean;
  notes: string | null;
  rowVersion: number | null;
}

export interface ClearanceList {
  total: number;
  /** An offboarding checklist exists (so the tab is shown); false hides it. */
  items: ClearanceTask[];
}

/** The person's open offboarding tasks. The tab is shown only when this list is not empty (the server's `kind` of the item says offboarding). */
export function readClearance(raw: unknown): ClearanceList {
  const items = list(obj(raw).items).filter((t) => t.kind === 'offboarding').map((t) => ({
    id: str(t.id) ?? '',
    title: i18n(t.title),
    status: str(t.status) ?? '',
    dueDate: str(t.dueDate),
    overdue: t.overdue === true,
    isClearance: t.isClearance === true,
    unclaimed: t.unclaimed === true,
    mine: t.mine === true,
    notes: str(t.notes),
    rowVersion: num(t.rowVersion),
  })).filter((t) => t.id !== '');
  return { total: items.length, items };
}

export async function fetchClearance(api: ApiClient): Promise<ClearanceList> {
  return readClearance((await api.json('GET', `${CHECKLIST}?mine=true&pageSize=100`)).body);
}

/** Marks a handover or clearance task done with an optional note (needs the server; the S1.25a endpoint). */
export async function markClearanceDone(api: ApiClient, task: Pick<ClearanceTask, 'id' | 'rowVersion'>, note: string): Promise<void> {
  await api.json('POST', `${CHECKLIST}/${encodeURIComponent(task.id)}/done`, { note: note.trim() || null, rowVersion: task.rowVersion });
}

/** Takes an unclaimed role-owned task (the server's rule: the first to claim takes it). */
export async function claimClearance(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `${CHECKLIST}/${encodeURIComponent(id)}/claim`, {});
}

/** Closes a handover task; a role's task nobody took yet is taken first (the server's rule: the first to claim has it). */
export async function closeClearance(api: ApiClient, task: ClearanceTask, note: string): Promise<void> {
  if (task.unclaimed) await claimClearance(api, task.id);
  await markClearanceDone(api, task.unclaimed ? { id: task.id, rowVersion: null } : task, note);
}
