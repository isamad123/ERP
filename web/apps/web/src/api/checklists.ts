// Hand-written client of checklists (slice S1.25a; FR-HRM-ONB-01, ONB-04). Templates, checklists and tasks go through these endpoints, which check access again (permission, data scope, the
// owner of a task). Texts in answers are server keys, shown through `useText().server(key)`.
import { requestJson } from './client';

export type ChecklistKind = 'onboarding' | 'offboarding';
export type TaskStatus = 'pending' | 'done' | 'not_applicable' | 'waived';
export const ACTION_KINDS = ['form', 'document', 'policy', 'bank_details', 'survey', 'check_in'] as const;
/** The action kinds that must name a form code, a document type code or a policy code. */
export const ACTION_NEEDS_REF: readonly string[] = ['form', 'document', 'policy', 'survey'];
export const OWNER_KINDS = ['hr', 'it', 'admin', 'manager', 'employee', 'finance', 'department'] as const;
export const ROLE_KINDS: readonly string[] = ['hr', 'it', 'admin', 'finance', 'department'];

export interface TemplateItem {
  id?: string | null; seq?: number | null; title: Record<string, string>; ownerKind: string; ownerRoleId: string | null; ownerRoleCode?: string | null; dueOffsetDays: number; isClearance: boolean;
  /** S1.73b (ONB-02, ONB-10): what the person does to close the item, and the form, document type or policy code it names. */
  actionKind?: string | null; actionRef?: string | null;
}
export interface TemplateRow {
  id: string; companyId: string; code: string; name: Record<string, string>; kind: ChecklistKind; appliesRule: { conditions?: RuleCondition[] }; seq: number | null; isActive: boolean; rowVersion: number;
  items: TemplateItem[] | null; itemCount: number;
}
/** A role a task can be given to: names only (R-3262). */
export interface RoleChoice { id: string; code: string; name: Record<string, string> }
export interface RuleCondition { attribute: string; field?: string; operator: string; values: unknown[]; subUnits?: boolean }
export interface TemplateWrite {
  companyId?: string; code?: string; name: Record<string, string>; kind?: ChecklistKind; appliesRule: { conditions: RuleCondition[] }; seq: number | null; items: TemplateItem[]; rowVersion?: number;
}
export interface Task {
  id: string; checklistId: string; employmentId: string; employeeNo: string; kind: ChecklistKind; seq: number; title: Record<string, string>; ownerKind: string; ownerUserId: string | null;
  unclaimed: boolean; mine: boolean; dueDate: string; isClearance: boolean; status: TaskStatus; overdue: boolean; notes: string | null; completedAt: string | null; rowVersion: number;
  actionKind?: string | null; actionRef?: string | null;
  /** G30: whether what the person's own open task asks for is really there; empty for everybody else's tasks. */
  actionDone?: boolean | null;
}
export interface Progress { total: number; closed: number; overdue: number }
export interface ChecklistRow {
  id: string; companyId: string; employmentId: string; employeeNo: string; kind: ChecklistKind; status: 'open' | 'completed' | 'cancelled'; templateId: string; templateCode: string;
  anchorDate: string | null; separationId: string | null; createdAt: string; completedAt: string | null; progress: Progress; rowVersion: number; items: Task[] | null;
}

// A false is sent: `mine` left out means "my own tasks" to the server (G22, A28).
const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '').map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const checklistsApi = {
  templates: (kind?: string, signal?: AbortSignal): Promise<{ items: TemplateRow[]; roles: RoleChoice[] | null }> => requestJson<{ items: TemplateRow[]; roles: RoleChoice[] | null }>('GET', '/api/hrm/checklist-setup/templates' + query({ ...(kind ? { kind } : {}), includeInactive: true }), { signal }),
  template: (id: string) => requestJson<TemplateRow>('GET', `/api/hrm/checklist-setup/templates/${id}`),
  createTemplate: (body: TemplateWrite) => requestJson<TemplateRow>('POST', '/api/hrm/checklist-setup/templates', { body }),
  changeTemplate: (id: string, body: TemplateWrite) => requestJson<TemplateRow>('PUT', `/api/hrm/checklist-setup/templates/${id}`, { body }),
  retireTemplate: (id: string) => requestJson<TemplateRow>('DELETE', `/api/hrm/checklist-setup/templates/${id}`),
  overview: (filter: { kind?: string; status?: string }, signal?: AbortSignal) => requestJson<{ items: ChecklistRow[]; total: number }>('GET', '/api/hrm/onboarding/checklists' + query({ ...filter, pageSize: 200 }), { signal }),
  tasksOf: (checklistId: string, signal?: AbortSignal) => requestJson<{ items: Task[]; total: number }>('GET', '/api/hrm/checklist-tasks' + query({ mine: false, checklistId, pageSize: 200 }), { signal }),
  start: (employmentId: string, body: { templateId?: string; anchorDate?: string }) => requestJson<ChecklistRow>('POST', `/api/hrm/employments/${employmentId}/checklists`, { body }),
  cancel: (id: string, rowVersion: number) => requestJson<ChecklistRow>('POST', `/api/hrm/checklists/${id}/cancel`, { body: { rowVersion } }),
  myTasks: (signal?: AbortSignal) => requestJson<{ items: Task[]; total: number }>('GET', '/api/hrm/checklist-tasks?pageSize=200', { signal }),
  claim: (id: string) => requestJson<Task>('POST', `/api/hrm/checklist-tasks/${id}/claim`, { body: {} }),
  done: (id: string, rowVersion: number) => requestJson<Task>('POST', `/api/hrm/checklist-tasks/${id}/done`, { body: { rowVersion } }),
  notApplicable: (id: string, rowVersion: number, note: string) => requestJson<Task>('POST', `/api/hrm/checklist-tasks/${id}/not-applicable`, { body: { rowVersion, note } }),
  waive: (id: string, rowVersion: number, note: string) => requestJson<Task>('POST', `/api/hrm/checklist-tasks/${id}/waive`, { body: { rowVersion, note } }),
  // S1.73b: pre-boarding and the buddy of a new hire.
  preboarding: (signal?: AbortSignal) => requestJson<{ employments: Preboarding[] }>('GET', '/api/hrm/me/preboarding', { signal }),
  startForm: (itemId: string) => requestJson<{ responseId: string; started: boolean }>('POST', `/api/hrm/checklist-tasks/${itemId}/start-form`, { body: {} }),
  myBuddies: (signal?: AbortSignal) => requestJson<{ items: BuddyOf[] }>('GET', '/api/hrm/my/buddy-of', { signal }),
  buddiesOf: (employmentId: string, signal?: AbortSignal) => requestJson<{ items: BuddyRow[] }>('GET', `/api/hrm/employments/${employmentId}/buddies`, { signal }),
  assignBuddy: (employmentId: string, buddyEmploymentId: string) => requestJson<{ status: string }>('POST', `/api/hrm/employments/${employmentId}/buddies`, { body: { buddyEmploymentId } }),
  endBuddy: (employmentId: string, reason: string) => requestJson<{ status: string }>('POST', `/api/hrm/employments/${employmentId}/buddies/end`, { body: { reason } }),
};

export interface PreboardingItem {
  id: string; title: Record<string, string>; dueDate: string; status: TaskStatus; overdue: boolean; actionKind: string | null; actionRef: string | null; actionDone: boolean | null; rowVersion: number;
}
export interface Preboarding {
  employmentId: string; employeeNo: string; status: string; joiningDate: string; daysToJoining: number; checklistId: string;
  buddy: { employeeNo: string; name: string; since: string } | null; progress: { total: number; closed: number }; items: PreboardingItem[];
}
export interface BuddyOf { employmentId: string; employeeNo: string; name: string; joiningDate: string; status: string; openItems: number; overdueItems: number; nextDue: string | null }
export interface BuddyRow { id: string; buddyEmploymentId: string; buddyEmployeeNo: string; buddyName: string; assignedOn: string; endedOn: string | null; endReason: string | null; status: 'active' | 'ended' }
