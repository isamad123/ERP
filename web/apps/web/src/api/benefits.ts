// Hand-written client of the benefits (slice S1.44a Build items 3 and 4; FR-HRM-CMP-05, CMP-03, GHR-06, FR-XM-32): plans, enrolments with dependants, claims, a person's own benefits and the
// allowances report. Amounts are the server's numbers shown through the money formatter and never worked out here; a person without the salary class gets no amount at all.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import { requestJson, sendText } from './client';
import type { RuleConditions } from './engagement';

const base = '/api/hrm/comp';
const enc = encodeURIComponent;
/** Premiums are typed and corrected on the benefits page, so they travel as digits (S1.97). */
const DECIMALS: ReadonlySet<string> = new Set(['employeePremium', 'employerPremium', 'amountApproved', 'amountClaimed', 'amount', 'approved', 'left']);
async function exact<T>(method: string, path: string, options: { body?: unknown; signal?: AbortSignal | undefined } = {}): Promise<T> {
  return fromJson<T>(await sendText(method, path, options.body === undefined ? undefined : toJson(options.body as FormValues, DECIMALS), options.signal) || '{}', DECIMALS);
}

export const PLAN_KINDS = ['medical', 'life_insurance', 'other_insurance', 'other'] as const;
export const CLAIM_STATUSES = ['submitted', 'approved', 'rejected', 'paid'] as const;
export type ClaimStatus = (typeof CLAIM_STATUSES)[number];

/** How approved claims are paid (G8, R-3310). */
export const PAID_VIA = ['outside', 'payroll', 'payment_run'] as const;
export type PaidVia = (typeof PAID_VIA)[number];
/** The coverage is the customer's own data: keys this page does not know are kept. A yearly limit travels as the digits typed. */
export interface Coverage {
  dependentsAllowed?: boolean; maxDependents?: number; levels?: string[]; yearlyLimit?: string | number; yearlyLimits?: Record<string, string | number>; limitYearStartMonth?: number; [other: string]: unknown;
}
export interface Plan {
  id: string; code: string; name: Record<string, string>; kind: string; provider: string | null; coverage: Coverage; eligibilityRule?: { conditions?: RuleConditions['conditions'] };
  employeePremiumComponentId: string | null; claimsPaidVia?: PaidVia; claimComponentId?: string | null; currencyCode: string; isActive: boolean; rowVersion: number;
}
/** What a plan allows in the benefit year of a day, and what is left of it. */
export interface YearLimit { amount: string; approved: string; left: string; from: string; to: string }
export interface Component { id: string; code: string; name?: Record<string, string> }
export interface PlanList { plans: Plan[]; premiumComponents?: Component[]; claimComponents?: Component[] }
export interface Dependant { id: string; relation: string | null; name: string | null }
export interface Enrollment {
  id: string; companyId: string; planId: string; planCode: string | null; planName: Record<string, string> | null; planKind: string | null; provider: string | null; currencyCode: string | null;
  employmentId: string; employeeNo: string | null; name: string | null; coverageLevel: string | null; policyNumber: string | null; validFrom: string; validTo: string | null;
  covered: Dependant[]; coveredRelationIds?: string[]; employeePremium?: string | null; employerPremium?: string | null; limit?: YearLimit; rowVersion: number;
}
export interface Claim {
  id: string; enrollmentId: string; employmentId: string | null; employeeNo: string | null; name: string | null; planCode: string | null; planName: Record<string, string> | null; currencyCode: string | null; claimDate: string;
  patient: string | null; patientRelationId: string | null; status: ClaimStatus; amountClaimed?: number | string; amountApproved?: number | string | null; rowVersion: number;
  claimNo?: string; paidVia?: PaidVia | null; paymentStatus?: 'none' | 'pending' | 'paid' | 'failed'; paidAt?: string | null; decisionReason?: string | null; movedReason?: string | null; limit?: YearLimit;
}
export interface AllowanceRow { employmentId: string; employeeNo: string; name: string; componentId: string; componentCode: string; componentName: string; kind: string; currencyCode: string; amount: number | null; percent: number | null; allowance: string | null; variable: boolean }
export interface AllowanceTotal { componentId: string; componentCode: string; kind: string; currencyCode: string; people: number; total: number }
/** A new plan, or what was changed of one: the server keeps what is not sent. */
export interface PlanInput {
  companyId?: string; code?: string; name?: Record<string, string>; kind?: string; /** Empty: taken away. */ provider?: string; employeePremiumComponentId?: string | null; noPremiumComponent?: boolean; claimsPaidVia?: PaidVia; claimComponentId?: string | null;
  eligibilityRule?: { conditions: RuleConditions['conditions'] }; coverage?: Coverage; rowVersion?: number;
}
export interface EnrolInput { planId: string; employmentId: string; validFrom: string; coverageLevel: string | null; employeePremium: string | null; employerPremium: string | null; policyNumber: string | null; coveredRelationIds: string[] }
/** A change of an enrolment from a day: only what was changed is sent, the server keeps the rest (S1.97, R-2945). */
export interface EnrolChange { validFrom: string; coverageLevel?: string; employeePremium?: string; employerPremium?: string; policyNumber?: string; coveredRelationIds?: string[] }
export const MOVE_WAYS = ['next_salary', 'payment_run'] as const;
export type MoveWay = (typeof MOVE_WAYS)[number];
export interface ClaimInput { enrollmentId: string; claimDate: string; amountClaimed: string; patientRelationId: string | null }

const post = <T,>(path: string, body?: unknown) => requestJson<T>('POST', path, { body });

export const benefitsApi = {
  plans: (companyId: string, signal?: AbortSignal) => requestJson<PlanList>('GET', `${base}/benefit-plans?companyId=${enc(companyId)}`, { signal }),
  createPlan: (body: PlanInput) => post<{ id: string }>(`${base}/benefit-plans`, body),
  changePlan: (id: string, body: PlanInput) => requestJson<unknown>('PUT', `${base}/benefit-plans/${enc(id)}`, { body }),
  switchPlan: (id: string, isActive: boolean) => requestJson<unknown>('PUT', `${base}/benefit-plans/${enc(id)}`, { body: { isActive } }),
  enrollments: (companyId: string, signal?: AbortSignal) => exact<{ enrollments: Enrollment[] }>('GET', `${base}/benefit-enrollments?companyId=${enc(companyId)}`, { signal }),
  enrol: (i: EnrolInput) => exact<{ id: string }>('POST', `${base}/benefit-enrollments`, { body: i }),
  change: (id: string, body: EnrolChange) => exact<{ id: string }>('POST', `${base}/benefit-enrollments/${enc(id)}/change`, { body }),
  end: (id: string, validTo: string) => post<unknown>(`${base}/benefit-enrollments/${enc(id)}/end`, { validTo }),
  claims: (companyId: string, status: string | null, signal?: AbortSignal) => exact<{ claims: Claim[] }>('GET', `${base}/benefit-claims?companyId=${enc(companyId)}${status ? `&status=${enc(status)}` : ''}`, { signal }),
  decide: (id: string, decision: 'approve' | 'reject', amountApproved: string | null, reason: string | null) => exact<unknown>('POST', `${base}/benefit-claims/${enc(id)}/decide`, { body: { decision, amountApproved, reason } }),
  paid: (id: string) => post<unknown>(`${base}/benefit-claims/${enc(id)}/paid`),
  /** Takes an approved claim out of the month it waits for (R-3539). */
  move: (id: string, way: MoveWay, reason: string) => post<unknown>(`${base}/benefit-claims/${enc(id)}/payment`, { way, reason }),
  mine: (signal?: AbortSignal) => exact<{ enrollments: Enrollment[]; claims: Claim[] }>('GET', '/api/hrm/my/benefits', { signal }),
  submitClaim: (i: ClaimInput) => exact<{ id: string }>('POST', `${base}/benefit-claims`, { body: i }),
  allowances: (companyId: string, kind: string | null, componentId: string | null, signal?: AbortSignal) =>
    requestJson<{ companyId: string; asOf: string; rows: AllowanceRow[]; totals: AllowanceTotal[]; undecided: { componentId: string; componentCode: string }[] }>('GET',
      `${base}/allowance-report?companyId=${enc(companyId)}${kind ? `&kind=${enc(kind)}` : ''}${componentId ? `&componentId=${enc(componentId)}` : ''}`, { signal }),
};
