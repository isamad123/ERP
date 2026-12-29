// Hand-written client of the compliance calendar and registers (slice S1.46a; FR-HRM-CPL-01, CPL-02, CPL-04). Obligations, tasks, register templates and the register runs go through these
// endpoints, which check access again. Texts in answers are server keys, shown through `useText().server(key)`. No statutory value is held here.
import { requestJson } from './client';
import { everyRow } from './every-page';

export type TaskStatus = 'upcoming' | 'due' | 'filed' | 'overdue' | 'not_applicable';
export const FREQUENCIES = ['weekly', 'monthly', 'quarterly', 'half_yearly', 'annual'] as const;
export type Frequency = (typeof FREQUENCIES)[number];
/** A monthly-based recurrence names the cycle's month, months after and due day; a weekly one (S1.54b G5) the week's last day (1 Monday to 7 Sunday) and the days after it. */
export interface Recurrence { frequency: Frequency; anchorMonth?: number; dueMonthsAfter?: number; dueDay?: number; weekEndsOn?: number; dueDaysAfter?: number }

export interface Obligation {
  id: string; companyId: string; code: string; name: Record<string, string>; authority: string; recurrence: Recurrence; leadDays: number[]; ownerRoleId: string | null; ownerRoleCode: string | null;
  templateCode: string | null; startsOn: string | null; endsOn: string | null; description: string | null; source: 'pack' | 'tenant'; isActive: boolean; openTasks: number; rowVersion: number;
}
export interface ObligationWrite {
  companyId?: string; code?: string; name: Record<string, string>; authority: string; recurrence: Recurrence; leadDays: number[]; ownerRoleId: string | null; templateCode: string | null;
  startsOn: string | null; endsOn: string | null; description: string | null; rowVersion?: number;
}
export interface ComplianceTask {
  id: string; companyId: string; obligationId: string; obligationCode: string; obligationName: Record<string, string>; authority: string; ownerRoleId: string | null; periodLabel: string;
  periodStart: string | null; periodEnd: string | null; dueDate: string; status: TaskStatus; effectiveStatus: TaskStatus; daysToDue: number; ownerUserId: string | null; filedOn: string | null;
  evidenceFileId: string | null; note: string | null; templateCode: string | null; rowVersion: number;
  /** The server's answer to whether this person may act on the task: by the right to change tasks, or because they are asked (R-3262). */
  mayAct?: boolean;
}
export interface TaskFilter { companyId?: string; status?: string; obligationId?: string; mine?: boolean; from?: string; to?: string }
export interface Summary { open: number; dueSoon: number; overdue: number }

export type RegisterKind = 'muster_roll' | 'wage_register';
export interface RegisterColumn { field: string; label: Record<string, string> }
export interface Template {
  id: string; companyId: string; code: string; name: Record<string, string>; kind: 'register' | 'return' | 'certificate'; registerKind: RegisterKind | null; authority: string | null;
  fileType: 'csv' | 'xlsx' | 'pdf'; layout: { columns?: RegisterColumn[] } & Record<string, unknown>; source: 'pack' | 'tenant'; versionNo: number; isActive: boolean; rowVersion: number;
}
/** R-582: a loaded return or tax-certificate template object with its pack of origin and validation record (read only). */
export interface TemplateObject {
  id: string; companyId: string; code: string; name: Record<string, string>; kind: 'return' | 'certificate'; authority: string | null; fileType: 'csv' | 'xlsx' | 'pdf';
  source: 'pack' | 'tenant'; versionNo: number; isActive: boolean; status: 'active' | 'retired';
  documentLayout: { code: string; activeLanguages: string[] } | null;
  pack: { packId: string; packVersion: string; objectVersion: string; changedByCustomer: boolean; retiredIn: string | null; validation: Record<string, unknown> | null } | null;
}
export interface TemplateWrite {
  companyId?: string; code?: string; name: Record<string, string>; registerKind: RegisterKind; fileType: 'csv' | 'xlsx'; layout: { columns: RegisterColumn[] }; rowVersion?: number;
}
export interface RegisterRun {
  template: { id: string; code: string; name: Record<string, string>; kind: RegisterKind; fileType: string; versionNo: number }; companyId: string; columns: RegisterColumn[];
  items: Record<string, string | null>[]; more: boolean; next: number | null; total: number | null;
}
export interface RegisterCatalogue { registers: { kind: RegisterKind; columns: string[] }[] }

export interface PackOverview { installed: { packId: string; version: string; title: Record<string, string> }[] }
export type ImpactEffect = 'add' | 'update' | 'keep' | 'unchanged' | 'retire' | 'keep_retired';
export interface ImpactItem { type: string; key: string; companyId: string | null; companyCode: string | null; effect: ImpactEffect; customerValue: Record<string, unknown> | null; packValue: Record<string, unknown> | null }
export interface Impact { packId: string; fromVersion: string | null; toVersion: string; counts: Record<string, number>; total: number; truncated: boolean; items: ImpactItem[]; unvalidated?: number; needsSecondApprover?: boolean }
export interface RunOption { id: string; runNo: string; companyId: string; status: string; kind?: string }

const root = '/api/hrm/compliance';
const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${encodeURIComponent(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export const complianceApi = {
  /** The obligations, and for whoever may change them the roles one can belong to (names only, R-3262). */
  obligations: (signal?: AbortSignal) => requestJson<{ items: Obligation[]; roles: { id: string; code: string; name: Record<string, string> }[] | null }>('GET', `${root}/obligations?includeInactive=true`, { signal }),
  createObligation: (body: ObligationWrite) => requestJson<Obligation>('POST', `${root}/obligations`, { body }),
  changeObligation: (id: string, body: ObligationWrite) => requestJson<Obligation>('PUT', `${root}/obligations/${id}`, { body }),
  retireObligation: (id: string) => requestJson<Obligation>('DELETE', `${root}/obligations/${id}`),
  generate: (id: string) => requestJson<{ made: number }>('POST', `${root}/obligations/${id}/generate`, { body: {} }),
  tasks: (filter: TaskFilter, signal?: AbortSignal) => requestJson<{ items: ComplianceTask[]; total: number }>('GET', `${root}/tasks${query({ ...filter, pageSize: 200 })}`, { signal }),
  summary: (companyId: string | undefined, signal?: AbortSignal) => requestJson<Summary>('GET', `${root}/summary${query({ companyId })}`, { signal }),
  file: (id: string, body: { fileId: string; filedOn?: string; note?: string; rowVersion: number }) => requestJson<ComplianceTask>('POST', `${root}/tasks/${id}/file`, { body }),
  notApplicable: (id: string, reason: string, rowVersion: number) => requestJson<ComplianceTask>('POST', `${root}/tasks/${id}/not-applicable`, { body: { reason, rowVersion } }),
  assign: (id: string, ownerUserId: string | null, rowVersion: number) => requestJson<ComplianceTask>('POST', `${root}/tasks/${id}/assign`, { body: { ownerUserId, rowVersion } }),
  templates: async (signal?: AbortSignal): Promise<Template[]> => (await requestJson<{ items: Template[] }>('GET', `${root}/templates?includeInactive=true`, { signal })).items,
  templateObjects: (signal?: AbortSignal) => requestJson<{ items: TemplateObject[]; packsReadable: boolean }>('GET', `${root}/template-objects`, { signal }),
  createTemplate: (body: TemplateWrite) => requestJson<Template>('POST', `${root}/templates`, { body }),
  changeTemplate: (id: string, body: TemplateWrite) => requestJson<Template>('PUT', `${root}/templates/${id}`, { body }),
  retireTemplate: (id: string) => requestJson<Template>('DELETE', `${root}/templates/${id}`),
  catalogue: (companyId: string | undefined, signal?: AbortSignal) => requestJson<RegisterCatalogue>('GET', `${root}/registers/catalogue${query({ companyId })}`, { signal }),
  run: (templateId: string, filter: { from?: string; to?: string; payRunId?: string; search?: string }, page: { limit: number; offset: number }, signal?: AbortSignal) =>
    requestJson<RegisterRun>('GET', `${root}/registers/${templateId}/run${query({ ...filter, ...page })}`, { signal }),
  finalRuns: async (signal?: AbortSignal): Promise<RunOption[]> =>
    (await everyRow<RunOption>('/api/hrm/pay-runs?sort=-runNo', signal)).filter((r) => ['locked', 'paid', 'posted', 'closed'].includes(r.status)),
  packs: (signal?: AbortSignal) => requestJson<PackOverview>('GET', '/api/cfg/packs/', { signal }),
  impact: (packId: string, signal?: AbortSignal) => requestJson<Impact>('GET', `/api/cfg/packs/${encodeURIComponent(packId)}/impact?objectType=statutory_return_template`, { signal }),
};

/** S1.75c (FR-HRM-CPL-03): one risk category of the compliance dashboard; a category the caller may not read is `available: false` with no count (never zero). */
export interface RiskItem { employmentId?: string; employeeNo?: string; flags?: string[]; endedOn?: string; taskId?: string; period?: string; dueDate?: string; daysOverdue?: number }
export interface RiskCategory {
  code: string; available: boolean; count: number | null; items: RiskItem[];
  /** G6: why a count of zero is no good news (the check is off, nothing was validated yet, tax numbers are left out); null when it is. */
  reason?: 'not_set_up' | 'not_set_up_somewhere' | 'not_checked' | 'tax_id_not_set_up' | null; payGroups?: number; uncheckedPayGroups?: number;
  /** The companies where the check is off, while others have it on. */
  notSetUpCompanies?: string[];
}
export const complianceRiskApi = {
  risk: (companyId: string | undefined, signal?: AbortSignal) =>
    requestJson<{ categories: RiskCategory[] }>('GET', `/api/hrm/compliance/risk${companyId ? `?companyId=${encodeURIComponent(companyId)}` : ''}`, { signal }),
};
