// Hand-written client of field tasks (slice S1.67c; FR-HRM-TFA-01 to -70 as built in S1.67a and S1.67b). Every endpoint checks its permission and data scope again; answers carry
// server keys, shown through `useText().server(key)`. An answer never holds a position except the map's single points (their own permission, every view logged), and the
// files of a task are fetched through the signed-in client (no token in an address).
import { problemOf, requestJson, send } from './client';

export const TASK_STATUSES = ['draft', 'assigned', 'acknowledged', 'in_progress', 'on_hold', 'submitted', 'returned', 'completed', 'rejected', 'closed'] as const;
export type TaskStatus = (typeof TASK_STATUSES)[number];
export const TASK_PRIORITIES = ['low', 'normal', 'high', 'urgent'] as const;
export const COMPLETION_MODES = ['each', 'shared'] as const;
export const REVIEWER_RULES = ['assigner', 'line_manager', 'named'] as const;
/** The task's file kinds (the attachment's document type) the evidence is told apart by. */
export const FILE_KINDS = { reference: 'task_reference', photo: 'task_photo', document: 'task_document', signature: 'task_signature' } as const;
export const TASK_OWNER = 'hrm.tasks';
export const EVIDENCE_ACCEPT = 'image/png,image/jpeg,application/pdf';

export interface TaskPersonRef { employmentId: string; employeeNo: string; name?: string | null }
export interface TaskAssigneeRef extends TaskPersonRef { via?: string }
export interface TaskListItem {
  id: string; taskNo: string; companyId: string; typeCode: string | null; title: string; priority: string; status: TaskStatus; overdue: boolean; startDate: string | null; dueAt: string | null; dueDate: string | null;
  parentTaskId: string | null; blockedReason: string | null; reassignFlagged: boolean; assignees: { employmentId: string; employeeNo: string }[]; rowVersion: number;
}
export interface TaskList { total: number; limit: number; offset: number; items: TaskListItem[] }
export interface TaskFilter { companyId?: string; status?: string; overdue?: boolean; priority?: string; dueFrom?: string; dueTo?: string; typeCode?: string; search?: string; employmentId?: string; limit?: number; offset?: number }

export interface Checkpoint { id: string; sortOrder: number; title: string; required: boolean; evidenceKinds: string[]; completedAt: string | null; completedBy: string | null; note: string | null; rowVersion: number }
export interface TaskPlace { siteId?: string; latitude?: number; longitude?: number; radiusM?: number | null }
export interface LocationPolicy { events: string[]; outOfArea: string; requiresAssignedLocation: boolean; toleranceM?: number | null; accuracyThresholdM?: number | null }
export interface EvidenceRules { photos: number; documents: number; signature: boolean; summaryRequired: boolean; workMinutesRequired: boolean }
export interface TaskDetail {
  id: string; taskNo: string; companyId: string; type: { code: string; versionNo: number; name: Record<string, string> }; templateId: string | null; title: string; description: string | null; instructions: string | null;
  deliverables: string | null; priority: string; status: TaskStatus; closureReason: string | null; overdue: boolean; startDate: string | null; dueAt: string | null; expectedMinutes: number | null; orgUnitId: string | null;
  locationId: string | null; assignerUserId: string | null; createdBy: string | null; reviewerRule: string | null; reviewerEmploymentId: string | null; completionMode: string; isGroup: boolean; parentTaskId: string | null;
  locationPolicy: LocationPolicy; evidenceRules: EvidenceRules; checkpointsOrdered: boolean; assignedLocation: TaskPlace | null; dependsOn: string[]; blockStart: boolean; reworkCount: number; reviewInstanceId: string | null;
  acknowledgedAt: string | null; startedAt: string | null; submittedAt: string | null; completedAt: string | null; closedAt: string | null; blockedReason: string | null; reassignFlaggedAt: string | null;
  assignees: TaskAssigneeRef[]; formerAssignees: (TaskPersonRef & { endedAt: string | null })[]; checkpoints: Checkpoint[]; instances?: { id: string; taskNo: string; status: string; dueAt: string | null }[];
  locationEvents: string[]; rowVersion: number;
  projectRef?: string | null; activityCode?: string | null; custom?: Record<string, unknown>;
  orgUnit?: Named | null; location?: Named | null; activity?: { code: string; name: Label } | null; dependencies?: { id: string; taskNo: string; status: string; title: string | null; readable: boolean }[];
}
export type Label = Record<string, string>
export interface Named { code: string; name: Record<string, string> }
export interface HistoryRow {
  id: string; kind: string; actorUserId: string | null; capturedAt: string; receivedAt: string; fromStatus: string | null; toStatus: string | null; reason: string | null; comment: string | null; visibility: string;
  workMinutes: number | null; details: Record<string, unknown> | null; fromPhone: boolean; actor?: TaskPersonRef | null;
}
export interface SubmissionFile { id: string; fileName: string | null; kind: string | null; contentType: string | null; scan: string | null }
export interface Submission {
  id: string; revisionNo: number; status: string; submittedAt: string; submittedBy: string | null; employmentId: string; summary: string | null; workMinutes: number | null; answers: unknown;
  files: SubmissionFile[]; recipientName: string | null; signatureFileId: string | null; signedAt: string | null; decidedAt: string | null; decidedBy: string | null; decisionComment: string | null;
  submitter?: TaskPersonRef | null; decider?: TaskPersonRef | null;
}
export interface VisibilityParty { kind: string; person?: TaskPersonRef | null; userId?: string | null; permission?: string | null; rule?: string | null }
export interface VisibilityItem { code: string; labelKey: string; gate: string | null; parties: VisibilityParty[] }
export interface Visibility { taskId: string; items: VisibilityItem[]; locationEvents: string[]; reviewerNotesHidden: boolean; never: string[] }
export interface ActivityAnswer {
  employmentId: string; employeeNo: string; from: string; to: string; total: number;
  tasks: { taskId: string; taskNo: string; typeCode: string | null; status: string; priority: string; dueAt: string | null; overdue: boolean; reworkCount: number }[];
  items: { taskId: string; taskNo: string; kind: string; fromStatus: string | null; toStatus: string | null; capturedAt: string; workMinutes: number | null }[];
}

export interface AssignmentCheck { people: (TaskPersonRef & { via: string })[]; warnings: { employmentId: string; kind: 'approved_leave' | 'rest_day' | 'workload' | 'outside_shift'; days?: string[]; openTasks?: number; limit?: number; start?: string; end?: string }[] }
export interface TaskWriteBody {
  companyId?: string; typeCode?: string; templateCode?: string; title?: string; description?: string; instructions?: string; deliverables?: string; priority?: string; startDate?: string; dueAt?: string;
  expectedMinutes?: number; orgUnitId?: string; locationId?: string; reviewerRule?: string; reviewerEmploymentId?: string; completionMode?: string; checkpoints?: { title: string; required: boolean; evidenceKinds: string[] }[];
  checkpointsOrdered?: boolean; assignedLocation?: { siteId?: string; latitude?: number; longitude?: number; radiusM?: number }; dependsOn?: string[]; blockStart?: boolean; rowVersion?: number; activityCode?: string; projectRef?: string; custom?: Record<string, unknown>;
}
export interface AssigneeWrite { kind: 'employee' | 'team' | 'department'; id: string }
export interface LocationReport { status: 'ok' | 'unavailable' | 'services_disabled'; latitude?: number; longitude?: number; accuracyM?: number; mockLocation?: boolean; reason?: string }

export interface RecurrenceWriteBody {
  companyId?: string; templateCode: string; assignees: AssigneeWrite[]; frequency: string; weekdays: number[]; monthDay?: number; startsOn: string; endsOn?: string; dueAfterDays: number; dueTime: string;
  reviewerRule: string; assignedSiteId?: string; custom?: Record<string, unknown>; rowVersion?: number;
}
export interface Recurrence extends Required<Pick<RecurrenceWriteBody, 'templateCode' | 'assignees' | 'frequency' | 'weekdays' | 'startsOn' | 'dueAfterDays' | 'dueTime' | 'reviewerRule'>> {
  id: string; companyId: string; monthDay: number | null; endsOn: string | null; assignedSiteId: string | null; custom: Record<string, unknown>; status: 'active' | 'stopped'; nextOn: string | null; lastOccurrenceOn: string | null;
  lastError: string | null; mine: boolean; rowVersion: number;
}

export interface TaskType {
  id: string; companyId: string; code: string; versionNo: number; name: Record<string, string>; description: string | null; locationPolicy: LocationPolicy; evidenceRules: EvidenceRules;
  checkpoints: { title: string; required: boolean; evidenceKinds: string[] }[]; checkpointsOrdered: boolean; completionMode: string; reviewerRule: string | null; fieldDuty: boolean;
  evidenceRetentionMonths: number | null; status: 'active' | 'superseded' | 'retired'; rowVersion: number;
}
export interface TaskTemplate {
  id: string; companyId: string; code: string; versionNo: number; name: Record<string, string>; typeCode: string | null; title: string | null; instructions: string | null; deliverables: string | null;
  priority: string | null; expectedMinutes: number | null; checkpoints: { title: string; required: boolean; evidenceKinds: string[] }[] | null; evidenceRules: EvidenceRules | null; reviewerRule: string | null;
  status: 'active' | 'superseded' | 'retired'; rowVersion: number;
}
export interface TypeWriteBody {
  companyId?: string; code?: string; name: Record<string, string>; description?: string; locationPolicy: LocationPolicy; evidenceRules: EvidenceRules; checkpoints: { title: string; required: boolean; evidenceKinds: string[] }[];
  checkpointsOrdered: boolean; completionMode: string; reviewerRule?: string; fieldDuty: boolean; evidenceRetentionMonths?: number | null; rowVersion?: number;
}
export interface TemplateWriteBody {
  companyId?: string; code?: string; name: Record<string, string>; typeCode: string; title: string; instructions?: string; deliverables?: string; priority?: string; expectedMinutes?: number | null;
  checkpoints?: { title: string; required: boolean; evidenceKinds: string[] }[]; evidenceRules?: EvidenceRules; reviewerRule?: string; rowVersion?: number;
}
export interface SetupPlan { preview?: boolean; plan: { newTypes: string[]; newTypeVersions: string[]; newTemplates: string[]; newTemplateVersions: string[] } }

export interface MapAggregate {
  mode: 'aggregated'; executive: boolean; total: number; byResult: { result: string; count: number }[]; byPlace: { locationId: string | null; name?: Record<string, string>; result: string; count: number }[]; byCell: { cell: string; result: string; count: number }[]; hiddenPlaces?: boolean;
}
export interface MapPoints {
  mode: 'points'; total: number; points: { taskId: string; kind: string; eventDate: string; capturedAt: string; result: string; distanceM: number | null; siteId: string | null; accuracyM: number | null; latitude: number; longitude: number }[];
}
export interface MapFilter { companyId?: string; locationId?: string; orgUnitId?: string; from?: string; to?: string; result?: string; eventKind?: string; detail?: boolean; senior?: boolean }

export const REPORT_CODES = ['assignment_completion', 'overdue', 'employee_activity', 'department_performance', 'field_activity_area', 'completion_turnaround', 'review_turnaround'] as const;
export type ReportCode = (typeof REPORT_CODES)[number];
export interface ReportAnswer {
  code?: string; group: string | null; groups: string[]; columns: string[]; definitions: { code: string; definitionKey: string }[]; total: number; offset: number; items: Record<string, unknown>[];
}
export interface ReportFilter { companyId?: string; from?: string; to?: string; typeCode?: string; employmentId?: string; groupBy?: string; search?: string; limit?: number; offset?: number }

const query = (values: Record<string, string | number | boolean | undefined | null>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== null && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};
// The assignee's actions are phone commands with receipts (S1.61); the web sends no `Idempotency-Key` (it is not a phone, there is no offline queue): the server's row lock and row version judge a repeat.
const post = <T>(path: string, body: unknown) => requestJson<T>('POST', path, { body });

export const tasksApi = {
  list: (filter: TaskFilter, signal?: AbortSignal) => requestJson<TaskList>('GET', '/api/hrm/tasks' + query(filter as Record<string, string | number | boolean>), { signal }),
  mine: (filter: TaskFilter, signal?: AbortSignal) => requestJson<TaskList>('GET', '/api/hrm/my/tasks' + query(filter as Record<string, string | number | boolean>), { signal }),
  get: (id: string, signal?: AbortSignal) => requestJson<TaskDetail>('GET', `/api/hrm/tasks/${id}`, { signal }),
  history: async (id: string, signal?: AbortSignal) => (await requestJson<{ items: HistoryRow[] }>('GET', `/api/hrm/tasks/${id}/history`, { signal })).items,
  submissions: async (id: string, signal?: AbortSignal) => (await requestJson<{ items: Submission[] }>('GET', `/api/hrm/tasks/${id}/submissions`, { signal })).items,
  visibility: (id: string, signal?: AbortSignal) => requestJson<Visibility>('GET', `/api/hrm/tasks/${id}/visibility`, { signal }),
  create: (body: TaskWriteBody) => post<TaskDetail>('/api/hrm/tasks', body),
  update: (id: string, body: TaskWriteBody) => requestJson<TaskDetail>('PUT', `/api/hrm/tasks/${id}`, { body }),
  check: (id: string, assignees: AssigneeWrite[]) => post<AssignmentCheck>(`/api/hrm/tasks/${id}/assignment-check`, { assignees }),
  assign: (id: string, assignees: AssigneeWrite[], rowVersion: number) => post<TaskDetail>(`/api/hrm/tasks/${id}/assign`, { assignees, rowVersion }),
  reassign: (id: string, body: { fromEmploymentId: string; toEmploymentId: string; reason: string; rowVersion: number }) => post<TaskDetail>(`/api/hrm/tasks/${id}/reassign`, body),
  refresh: (id: string, rowVersion: number) => post<{ added: unknown[] }>(`/api/hrm/tasks/${id}/refresh-assignees`, { rowVersion }),
  act: (id: string, action: 'cancel' | 'close' | 'reopen' | 'hold' | 'resume' | 'acknowledge' | 'rework', body: { reason?: string; comment?: string; rowVersion: number }) => post<TaskDetail>(`/api/hrm/tasks/${id}/${action}`, body),
  comment: (id: string, text: string, visibility: 'all' | 'reviewers') => post<unknown>(`/api/hrm/tasks/${id}/comments`, { text, visibility }),
  start: (id: string, body: { location?: LocationReport; rowVersion: number }) => post<TaskDetail>(`/api/hrm/tasks/${id}/start`, body),
  progress: (id: string, body: { comment?: string; workMinutes?: number }) => post<TaskDetail>(`/api/hrm/tasks/${id}/progress`, body),
  checkpoint: (id: string, checkpointId: string, body: { note?: string; location?: LocationReport }) => post<TaskDetail>(`/api/hrm/tasks/${id}/checkpoints/${checkpointId}/complete`, body),
  submit: (id: string, body: { summary?: string; workMinutes?: number; fileIds: string[]; signatureFileId?: string; recipientName?: string; location?: LocationReport; rowVersion: number }) => post<TaskDetail>(`/api/hrm/tasks/${id}/submit`, body),
  cannotPerform: (id: string, body: { blocker: string; comment?: string }) => post<TaskDetail>(`/api/hrm/tasks/${id}/cannot-perform`, body),
  blockers: async (signal?: AbortSignal) => (await requestJson<{ items: { code: string; label: { en?: string | null; ur?: string | null } }[] }>('GET', '/api/hrm/task-blockers', { signal })).items,
  activities: async (signal?: AbortSignal) => (await requestJson<{ items: { code: string; label: Label }[] }>('GET', '/api/hrm/task-activities', { signal })).items,
  repeats: async (companyId: string, signal?: AbortSignal) => (await requestJson<{ items: Recurrence[] }>('GET', '/api/hrm/task-recurrences' + query({ companyId }), { signal })).items,
  saveRepeat: (id: string | null, body: RecurrenceWriteBody) => requestJson<Recurrence>(id ? 'PUT' : 'POST', id ? `/api/hrm/task-recurrences/${id}` : '/api/hrm/task-recurrences', { body }),
  stopRepeat: (id: string, rowVersion: number) => post<Recurrence>(`/api/hrm/task-recurrences/${id}/stop`, { rowVersion }),
  myActivity: (from?: string, to?: string, signal?: AbortSignal) => requestJson<ActivityAnswer>('GET', '/api/hrm/my/task-activity' + query({ from, to }), { signal }),
  activityOf: (employmentId: string, from?: string, to?: string, signal?: AbortSignal) => requestJson<ActivityAnswer>('GET', `/api/hrm/employments/${employmentId}/task-activity` + query({ from, to }), { signal }),
  map: (filter: MapFilter, signal?: AbortSignal) => requestJson<MapAggregate | MapPoints>('GET', '/api/hrm/task-map' + query(filter as Record<string, string | boolean>), { signal }),
  report: (code: ReportCode, filter: ReportFilter, signal?: AbortSignal) => requestJson<ReportAnswer>('GET', `/api/hrm/task-reports/${code.replace(/_/g, '-')}` + query(filter as Record<string, string | number>), { signal }),
  /** Upload one evidence file (a photograph, a document, the recipient's signature or a reference document) to the task; the kind is the attachment's document type. */
  upload: async (taskId: string, file: File, kind: string): Promise<{ id: string; fileName: string }> => {
    const form = new FormData();
    form.set('OwnerType', TASK_OWNER);
    form.set('OwnerId', taskId);
    form.set('DocumentType', kind);
    form.set('File', file, file.name);
    const response = await send('POST', '/api/doc/attachments', { form });
    if (!response.ok) throw await problemOf(response);
    return (await response.json()) as { id: string; fileName: string };
  },
  fileContent: async (id: string): Promise<Blob> => {
    const response = await send('GET', `/api/doc/attachments/${id}/content`);
    if (!response.ok) throw await problemOf(response);
    return await response.blob();
  },
};

export const taskSetupApi = {
  types: async (companyId: string, includeRetired: boolean, signal?: AbortSignal) => (await requestJson<{ items: TaskType[] }>('GET', '/api/hrm/task-types' + query({ companyId, includeRetired }), { signal })).items,
  createType: (body: TypeWriteBody) => post<TaskType>('/api/hrm/task-types', body),
  newTypeVersion: (id: string, body: TypeWriteBody) => post<TaskType>(`/api/hrm/task-types/${id}/versions`, body),
  retireType: (id: string, rowVersion: number) => post<TaskType>(`/api/hrm/task-types/${id}/retire`, { rowVersion }),
  templates: async (companyId: string, includeRetired: boolean, signal?: AbortSignal) => (await requestJson<{ items: TaskTemplate[] }>('GET', '/api/hrm/task-templates' + query({ companyId, includeRetired }), { signal })).items,
  createTemplate: (body: TemplateWriteBody) => post<TaskTemplate>('/api/hrm/task-templates', body),
  newTemplateVersion: (id: string, body: TemplateWriteBody) => post<TaskTemplate>(`/api/hrm/task-templates/${id}/versions`, body),
  retireTemplate: (id: string, rowVersion: number) => post<TaskTemplate>(`/api/hrm/task-templates/${id}/retire`, { rowVersion }),
  export: (companyId: string, signal?: AbortSignal) => requestJson<Record<string, unknown>>('GET', '/api/hrm/task-setup/export' + query({ companyId }), { signal }),
  import: (companyId: string, pkg: unknown, preview: boolean) => post<SetupPlan>('/api/hrm/task-setup/import', { companyId, package: pkg, preview }),
};
