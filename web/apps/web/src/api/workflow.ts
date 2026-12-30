// Hand-written clients of the approval inbox (slice S1.12d Build items 20 to 22): the workflow inbox, its counts, task
// details with the actions the engine allows, decisions, claim and release, bulk approval (contract "Workflow API") and
// the pending maker-checker requests with their decisions (contract "Access-control API", S1.06; list S1.12d). The
// server checks every request again; the screen shows its answers as confirmed, never assumed (spec 13 STA-06).
import { requestJson } from './client';

export type Names = Record<string, string>;

/** A name in the person's language, else English, else any. */
export function nameOf(names: Names | null | undefined, locale: string): string {
  if (!names) return '';
  return names[locale] ?? names.en ?? Object.values(names)[0] ?? '';
}

export interface InboxItem {
  taskId: string;
  instanceId: string;
  documentType: string;
  documentId: string;
  companyId: string;
  title: Names;
  link: string;
  stepKey: string;
  stepName: Names;
  requesterUserId: string;
  requesterName: string | null;
  receivedAt: string;
  dueAt: string | null;
  queue: boolean;
  roleId: string | null;
  waitingForInformation: boolean;
  module: string;
  actingForUserId: string | null;
  actingForName: string | null;
  overdue: boolean;
  escalationLevel: number;
  bulkApproval: boolean;
}

export interface InboxTypeCount {
  documentType: string;
  module: string;
  name: Names;
  count: number;
  overdue: number;
}

export interface InboxCountsFull {
  total: number;
  overdue: number;
  documentTypes: InboxTypeCount[];
  changeApprovals: number;
  /** Whether this person sees the list of changes waiting for a second person (the server's own check of that list). */
  seesChanges: boolean;
}

export interface InboxFilters {
  module?: string | undefined;
  documentType?: string | undefined;
  companyId?: string | undefined;
  requesterUserId?: string | undefined;
  step?: string | undefined;
  waiting?: boolean | undefined;
  overdue?: boolean | undefined;
  receivedFrom?: string | undefined;
  receivedTo?: string | undefined;
  sort?: 'received' | 'due' | undefined;
}

export type TaskAction = 'approve' | 'reject' | 'return' | 'ask' | 'reassign' | 'claim' | 'release';

export interface FieldValue {
  name: string;
  type: string;
  label: Names;
  value: unknown;
  displayName: string | null;
  displayNames: Names | null;
}

export interface HistoryEntry {
  id: string;
  taskId: string | null;
  event: string;
  actorId: string | null;
  actingForUserId: string | null;
  at: string;
  details: Record<string, unknown>;
  actorName: string | null;
  actingForName: string | null;
}

export interface TaskDetail {
  task: {
    id: string;
    stepKey: string;
    stepName: Names;
    status: string;
    dueAt: string | null;
    infoRequestedAt: string | null;
    claimedAt: string | null;
    escalationLevel: number;
  };
  request: {
    id: string;
    documentType: string;
    documentId: string;
    companyId: string;
    status: string;
    /** Absent where the reader need not know who asked. */
    requesterUserId: string | null;
    startedAt: string;
    title: Names;
    link: string;
  };
  history: HistoryEntry[];
  context: {
    module: string;
    documentTypeName: Names;
    requesterName: string | null;
    actingForName: string | null;
    queue: boolean;
    bulkApproval: boolean;
    fields: FieldValue[];
    actions: TaskAction[];
    reasonRequired: TaskAction[];
    /** The labels of what the request keeps back because it would tell one person's pay (R-2693): the document's own page has it. */
    leftOut?: Names[];
  };
}

export interface DecisionResult {
  instanceId: string;
  status: string;
  openTaskIds: string[];
}

export interface BulkResult {
  done: number;
  refused: number;
  results: { taskId: string; outcome: 'approved' | 'refused'; status: string | null; error: string | null }[];
}

/** The summary of the caller's inbox for the workspace (slice S1.69a): counts by type and age, and whether bulk approval is switched on. */
export interface InboxAgeBucket { bucket: '0_1' | '2_3' | '4_7' | '8_plus'; count: number }
export interface InboxSummaryType { documentType: string; module: string; name: Names; count: number; overdue: number; escalated: number; delegated: number; bulkApproval: boolean; ages: InboxAgeBucket[] }
export interface InboxSummary { total: number; overdue: number; escalated: number; delegated: number; bulkEnabled: boolean; documentTypes: InboxSummaryType[]; ages: InboxAgeBucket[] }

/** What a bulk approval would decide now (nothing is written): `eligible`, or `refused` with the server's reason key. */
export interface BulkCheck { eligible: number; refused: number; items: { taskId: string; outcome: 'eligible' | 'refused'; error: string | null }[] }

export interface ChangeDetail {
  label: string;
  type: 'text' | 'date' | 'names' | 'items' | 'key';
  text: string | null;
  date: string | null;
  names: Names | null;
  items: string[] | null;
}

export interface ChangeRequest {
  id: string;
  kind: string;
  requestedBy: string;
  requestedByName: string | null;
  requestedAt: string;
  /** Until when it can be decided; null: as long as what it belongs to is open (R-3612). */
  expiresAt: string | null;
  reason: string | null;
  subject: Names | null;
  details: ChangeDetail[];
  canApprove: boolean;
  approveProblem: string | null;
  /** The draft that a held activation publishes (S1.74d2). */
  versionId?: string | null;
}

export interface PendingChanges {
  toDecide: ChangeRequest[];
  mine: ChangeRequest[];
}

function query(values: Record<string, string | boolean | undefined>): string {
  const params = new URLSearchParams();
  for (const [name, value] of Object.entries(values)) {
    if (value !== undefined && value !== '') params.set(name, String(value));
  }
  const text = params.toString();
  return text ? `?${text}` : '';
}

/** Whom a request waits for: a person, a role's queue, or nobody (neither). `taskId` is what is passed on (G26). */
export interface Waiting { person: string | null; role: Names | null; taskId: string }
export interface TaskPerson { id: string; displayName: string; username: string }

/** A request in the administrators' overview (S1.99). A confidential one names nobody; `waitingFor` is told to administrators of its company only; `canCancel` is the server's own answer for this person. */
export interface MonitorItem {
  id: string; documentType: string; companyId: string; status: 'running' | 'returned' | 'approved' | 'rejected' | 'cancelled' | 'failed'; startedAt: string; completedAt: string | null; title: Names; link: string;
  openTasks: number; overdue: boolean; cannotAssign: boolean; typeName: Names | null; requesterName: string | null; confidential: boolean; canCancel: boolean; canPassOn: boolean; waitingFor: Waiting[] | null;
}
export interface MonitorFilters { status?: string | undefined; companyId?: string | undefined; documentType?: string | undefined; overdue?: boolean | undefined; cannotAssign?: boolean | undefined; after?: string | undefined }
export interface RequestDetail { request: { id: string; status: string }; history: HistoryEntry[] }

const id = (value: string) => encodeURIComponent(value);

/** The overview of requests for administrators (S1.10b, page S1.99): what a person sees and may cancel is decided by the server, request by request. */
export const monitor = {
  list: (filters: MonitorFilters, limit: number) => requestJson<MonitorItem[]>('GET', `/api/wf/instances${query({ ...filters, limit: String(limit) })}`),
  one: (instanceId: string) => requestJson<RequestDetail>('GET', `/api/wf/instances/${id(instanceId)}`),
  cancel: (instanceId: string, reason: string) => requestJson<DecisionResult>('POST', `/api/wf/instances/${id(instanceId)}/cancel`, { body: { reason } }),
};

export const workflow = {
  inbox: (filters: InboxFilters) => requestJson<InboxItem[]>('GET', `/api/wf/inbox${query({ ...filters })}`),
  counts: () => requestJson<InboxCountsFull>('GET', '/api/wf/inbox/counts'),
  task: (taskId: string) => requestJson<TaskDetail>('GET', `/api/wf/tasks/${id(taskId)}`),
  decide: (taskId: string, action: 'approve' | 'reject' | 'return', comment: string | null) =>
    requestJson<DecisionResult>('POST', `/api/wf/tasks/${id(taskId)}/${action}`, { body: { comment } }),
  ask: (taskId: string, question: string) => requestJson<DecisionResult>('POST', `/api/wf/tasks/${id(taskId)}/ask`, { body: { question } }),
  /** Whom the task can be passed on to: the server's own rule, asked again when it is done and when they decide (G26, R-3925). */
  people: (taskId: string, search: string, signal?: AbortSignal) => requestJson<TaskPerson[]>('GET', `/api/wf/tasks/${id(taskId)}/people${query({ search })}`, signal ? { signal } : {}),
  passOn: (taskId: string, toUserId: string, reason: string) => requestJson<DecisionResult>('POST', `/api/wf/tasks/${id(taskId)}/reassign`, { body: { toUserId, reason } }),
  claim: (taskId: string) => requestJson<DecisionResult>('POST', `/api/wf/tasks/${id(taskId)}/claim`, { body: {} }),
  release: (taskId: string) => requestJson<DecisionResult>('POST', `/api/wf/tasks/${id(taskId)}/release`, { body: {} }),
  summary: () => requestJson<InboxSummary>('GET', '/api/wf/inbox/summary'),
  bulkCheck: (taskIds: string[]) => requestJson<BulkCheck>('POST', '/api/wf/tasks/bulk-check', { body: { taskIds } }),
  /** `confirmedCount` is the number the person was shown and confirmed; the server approves nothing when it differs from the tasks sent. */
  bulkApprove: (taskIds: string[], comment: string | null, confirmedCount: number) => requestJson<BulkResult>('POST', '/api/wf/tasks/bulk-approve', { body: { taskIds, comment, confirmedCount } }),
};

export const changes = {
  pending: () => requestJson<PendingChanges>('GET', '/api/iam/maker-checker-requests/pending'),
  approve: (requestId: string, reason: string | null) => requestJson<{ outcome: string }>('POST', `/api/iam/maker-checker-requests/${id(requestId)}/approve`, { body: { reason } }),
  reject: (requestId: string, reason: string) => requestJson<{ outcome: string }>('POST', `/api/iam/maker-checker-requests/${id(requestId)}/reject`, { body: { reason } }),
};
