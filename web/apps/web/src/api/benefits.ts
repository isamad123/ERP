// Hand-written client of the benefits (slice S1.44a Build items 3 and 4; FR-HRM-CMP-05, CMP-03, GHR-06, FR-XM-32): plans, enrolments with dependants, claims, a person's own benefits and the
// allowances report. Amounts are the server's numbers shown through the money formatter and never worked out here; a person without the salary class gets no amount at all.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import { requestJson, sendText } from './client';

const base = '/api/hrm/comp';
const enc = encodeURIComponent;
/** Premiums are typed and corrected on the benefits page, so they travel as digits (S1.97). */
const DECIMALS: ReadonlySet<string> = new Set(['employeePremium', 'employerPremium', 'amountApproved', 'amountClaimed']);
async function exact<T>(method: string, path: string, options: { body?: unknown; signal?: AbortSignal | undefined } = {}): Promise<T> {
  return fromJson<T>(await sendText(method, path, options.body === undefined ? undefined : toJson(options.body as FormValues, DECIMALS), options.signal) || '{}', DECIMALS);
}

export const PLAN_KINDS = ['medical', 'life_insurance', 'other_insurance', 'other'] as const;
export const CLAIM_STATUSES = ['submitted', 'approved', 'rejected', 'paid'] as const;
export type ClaimStatus = (typeof CLAIM_STATUSES)[number];

export interface Plan {
  id: string; code: string; name: Record<string, string>; kind: string; provider: string | null; coverage: { dependentsAllowed?: boolean; maxDependents?: number; levels?: string[] };
  employeePremiumComponentId: string | null; currencyCode: string; isActive: boolean; rowVersion: number;
}
export interface Dependant { id: string; relation: string | null; name: string | null }
export interface Enrollment {
  id: string; companyId: string; planId: string; planCode: string | null; planName: Record<string, string> | null; planKind: string | null; provider: string | null; currencyCode: string | null;
  employmentId: string; employeeNo: string | null; name: string | null; coverageLevel: string | null; policyNumber: string | null; validFrom: string; validTo: string | null;
  covered: Dependant[]; coveredRelationIds?: string[]; employeePremium?: string | null; employerPremium?: string | null; rowVersion: number;
}
export interface Claim {
  id: string; enrollmentId: string; employmentId: string | null; employeeNo: string | null; name: string | null; planCode: string | null; planName: Record<string, string> | null; currencyCode: string | null; claimDate: string;
  patient: string | null; patientRelationId: string | null; status: ClaimStatus; amountClaimed?: number | string; amountApproved?: number | string | null; rowVersion: number;
}
export interface AllowanceRow { employmentId: string; employeeNo: string; name: string; componentId: string; componentCode: string; componentName: string; kind: string; currencyCode: string; amount: number | null; percent: number | null }
export interface AllowanceTotal { componentId: string; componentCode: string; kind: string; currencyCode: string; people: number; total: number }
export interface PlanInput { companyId: string; code: string; name: Record<string, string>; kind: string; provider: string | null; employeePremiumComponentId: string | null; dependentsAllowed: boolean; maxDependents: number | null }
export interface EnrolInput { planId: string; employmentId: string; validFrom: string; coverageLevel: string | null; employeePremium: string | null; employerPremium: string | null; policyNumber: string | null; coveredRelationIds: string[] }
/** A change of an enrolment from a day: only what was changed is sent, the server keeps the rest (S1.97, R-2945). */
export interface EnrolChange { validFrom: string; coverageLevel?: string; employeePremium?: string; employerPremium?: string; policyNumber?: string; coveredRelationIds?: string[] }
export interface ClaimInput { enrollmentId: string; claimDate: string; amountClaimed: string }
export interface Component { id: string; code: string }

const post = <T,>(path: string, body?: unknown) => requestJson<T>('POST', path, { body });

export const benefitsApi = {
  plans: (companyId: string, signal?: AbortSignal) => requestJson<{ plans: Plan[] }>('GET', `${base}/benefit-plans?companyId=${enc(companyId)}`, { signal }),
  components: (companyId: string, signal?: AbortSignal) => requestJson<{ items: Component[] }>('GET', `/api/hrm/pay-components?companyId=${enc(companyId)}`, { signal }),
  createPlan: (i: PlanInput) => post<{ id: string }>(`${base}/benefit-plans`, {
    companyId: i.companyId, code: i.code, name: i.name, kind: i.kind, provider: i.provider, employeePremiumComponentId: i.employeePremiumComponentId,
    eligibilityRule: { conditions: [] }, coverage: { dependentsAllowed: i.dependentsAllowed, ...(i.maxDependents === null ? {} : { maxDependents: i.maxDependents }) },
  }),
  switchPlan: (id: string, isActive: boolean) => requestJson<unknown>('PUT', `${base}/benefit-plans/${enc(id)}`, { body: { isActive } }),
  enrollments: (companyId: string, signal?: AbortSignal) => exact<{ enrollments: Enrollment[] }>('GET', `${base}/benefit-enrollments?companyId=${enc(companyId)}`, { signal }),
  enrol: (i: EnrolInput) => exact<{ id: string }>('POST', `${base}/benefit-enrollments`, { body: i }),
  change: (id: string, body: EnrolChange) => exact<{ id: string }>('POST', `${base}/benefit-enrollments/${enc(id)}/change`, { body }),
  end: (id: string, validTo: string) => post<unknown>(`${base}/benefit-enrollments/${enc(id)}/end`, { validTo }),
  claims: (companyId: string, status: string | null, signal?: AbortSignal) => requestJson<{ claims: Claim[] }>('GET', `${base}/benefit-claims?companyId=${enc(companyId)}${status ? `&status=${enc(status)}` : ''}`, { signal }),
  decide: (id: string, decision: 'approve' | 'reject', amountApproved: string | null) => exact<unknown>('POST', `${base}/benefit-claims/${enc(id)}/decide`, { body: { decision, amountApproved } }),
  paid: (id: string) => post<unknown>(`${base}/benefit-claims/${enc(id)}/paid`),
  mine: (signal?: AbortSignal) => exact<{ enrollments: Enrollment[]; claims: Claim[] }>('GET', '/api/hrm/my/benefits', { signal }),
  submitClaim: (i: ClaimInput) => exact<{ id: string }>('POST', `${base}/benefit-claims`, { body: i }),
  allowances: (companyId: string, kind: string | null, componentId: string | null, signal?: AbortSignal) =>
    requestJson<{ companyId: string; asOf: string; rows: AllowanceRow[]; totals: AllowanceTotal[] }>('GET',
      `${base}/allowance-report?companyId=${enc(companyId)}${kind ? `&kind=${enc(kind)}` : ''}${componentId ? `&componentId=${enc(componentId)}` : ''}`, { signal }),
};
