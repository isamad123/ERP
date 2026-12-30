// Hand-written client of the mandatory training, certification and learning report services (slice S1.50b; FR-HRM-LND-04 to LND-07). Amounts, hours and percents arrive as exact decimal
// strings and are shown through the formatters, never through a floating-point number. Texts in answers are server keys.
import { requestJson } from './client';
import type { Names } from './learning';
import type { EligibilityRule } from './performance';

const enc = encodeURIComponent;
const base = '/api/hrm/learning';

export type RequirementStatus = 'due' | 'overdue' | 'completed' | 'waived';
export type CertState = 'valid' | 'expiring' | 'expired';

export interface TrainingRule {
  id: string; companyId: string; courseId: string; courseCode: string; courseName: Names; appliesRule: EligibilityRule; dueWithinDays: number; recurrenceMonths: number | null; startsOn: string | null;
  status: string; rowVersion: number; counts: { due: number; overdue: number; completed: number; waived: number };
}
export interface RuleBody { companyId?: string; courseId?: string; appliesRule: EligibilityRule; dueWithinDays: number; recurrenceMonths?: number; startsOn?: string; rowVersion?: number }
export interface Requirement {
  id: string; ruleId: string; employmentId: string; employeeNo: string | null; name: string | null; unitId: string | null; unitName: string | null; courseId: string; courseCode: string; courseName: Names;
  dueDate: string; status: RequirementStatus; renewal: boolean; daysOverdue: number; completedOn: string | null; learningRecordId: string | null; certificateExpiresOn: string | null; waivedReason: string | null; rowVersion: number;
}
export interface Certification {
  recordId: string; employmentId: string; employeeNo: string | null; name: string | null; unitId: string | null; unitName: string | null; title: string; courseId: string | null; courseCode: string | null;
  completedOn: string; expiresOn: string | null; daysLeft: number | null; state: CertState; certificateFileId: string | null; renewal: { courseId: string; openSessions: number } | null;
}
export interface Money { currency: string; amount: string }
export interface HoursCostRow { unitId: string | null; unitName: string | null; people: number; records: number; hours: string; cost: Money[] }
export interface BudgetRow {
  unitId: string | null; unitName: string | null; budget: string | null; actual: Money[]; remaining: string | null; comparable: boolean;
  byMonth: { month: string; cost: Money[] }[]; byCourse: { courseId: string; courseCode: string | null; cost: Money[] }[];
}
export interface BudgetActual { year: number; rows: BudgetRow[] }
export interface HoursCost { from: string; to: string; rows: HoursCostRow[]; totals: { records: number; hours: string; cost: Money[] } }
export interface ComplianceRow { unitId: string | null; unitName: string | null; employees: number; completed: number; renewalAhead: number; due: number; overdue: number; waived: number; overdueEmployees: number; compliancePct: string | null }
export interface ComplianceReport { rows: ComplianceRow[]; totals: Omit<ComplianceRow, 'unitId' | 'unitName'> & { unitId?: string | null; unitName?: string | null } }
export interface ExpiringReport { rows: { total: number; certifications: Certification[] }; byUnit: { unitId: string | null; unitName: string | null; expiring: number; expired: number; valid: number }[] }

const query = (params: Record<string, string | undefined>): string => {
  const parts = Object.entries(params).filter(([, v]) => v).map(([k, v]) => `${k}=${enc(v as string)}`);
  return parts.length ? `?${parts.join('&')}` : '';
};
const get = <T>(path: string, signal?: AbortSignal) => requestJson<T>('GET', path, signal ? { signal } : {});

export const trainingApi = {
  rules: async (filter: { courseId?: string; status?: string }, signal?: AbortSignal) => (await get<{ rules: TrainingRule[] }>(`${base}/training-rules${query(filter)}`, signal)).rules,
  createRule: (body: RuleBody) => requestJson<{ id: string; rowVersion: number; created: number; completed: number }>('POST', `${base}/training-rules`, { body }),
  updateRule: (id: string, body: RuleBody) => requestJson<unknown>('PUT', `${base}/training-rules/${enc(id)}`, { body }),
  deactivateRule: (id: string, rowVersion?: number) => requestJson<{ waived: number }>('POST', `${base}/training-rules/${enc(id)}/deactivate`, { body: rowVersion === undefined ? {} : { rowVersion } }),
  applyRule: (id: string) => requestJson<{ created: number; completed: number; nextRounds: number }>('POST', `${base}/training-rules/${enc(id)}/apply`, { body: {} }),
  requirements: (filter: { status?: string; unitId?: string; courseId?: string }, signal?: AbortSignal) =>
    get<{ total: number; requirements: Requirement[] }>(`${base}/requirements${query({ ...filter, limit: '200' })}`, signal),
  myRequirements: (signal?: AbortSignal) => get<{ total: number; requirements: Requirement[] }>(`${base}/my/requirements`, signal),
  waive: (id: string, reason: string) => requestJson<unknown>('POST', `${base}/requirements/${enc(id)}/waive`, { body: { reason } }),
  certifications: (filter: { state?: string; unitId?: string }, signal?: AbortSignal) =>
    get<{ total: number; certifications: Certification[] }>(`${base}/certifications${query({ ...filter, limit: '200' })}`, signal),
  myCertifications: (signal?: AbortSignal) => get<{ total: number; certifications: Certification[] }>(`${base}/my/certifications`, signal),
  hoursCost: (from: string, to: string, signal?: AbortSignal) => get<HoursCost>(`${base}/reports/hours-cost${query({ from, to })}`, signal),
  budgetActual: (year: number, signal?: AbortSignal) => get<BudgetActual>(`${base}/reports/budget-actual?year=${year}`, signal),
  compliance: (signal?: AbortSignal) => get<ComplianceReport>(`${base}/reports/compliance`, signal),
  expiring: (signal?: AbortSignal) => get<ExpiringReport>(`${base}/reports/expiring`, signal),
};
