// Hand-written client of off-cycle pay (slice S1.39b Build items 6 to 10; FR-HRM-PAY-08, -09, -15, -16, FR-XM-27): pending retroactive adjustments of a pay group with their deferral
// and cancellation, bonus batches (preview, release request, released list), salary holds and their release, reversals of results before payment, and the off-cycle run actions.
// Every request that changes money waits for a second person (the answer is 202 with the request); amounts are salary-class and absent from an answer the person may not read.
// S1.62b: the claims and released salaries an expense payment or held-salary release run would pay, and those runs' creation.
import { requestJson } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;

export interface RetroView {
  id: string; employmentId: string; employeeNo: string; componentId: string; componentCode: string; originalRunId: string; originalRunNo: string; payGroupId: string;
  periodStart: string; periodEnd: string; causeType: string; causeId: string | null; workedOutAt: string; status: string; appliedInRunId: string | null; appliedInRunNo: string | null;
  currencyCode: string; amount?: number;
}

export interface BonusLine { employmentId: string; employeeNo: string; amount: number | null; basisAmount: number | null; problem: string | null; explanation: string }
export interface BonusPreview {
  policyId: string; policyVersionId: string; policyCode: string; payPeriodId: string; asOf: string; target: 'regular' | 'bonus'; componentCode: string; currencyCode: string; basis: string;
  employees: number; total: number; lines: BonusLine[]; batchId?: string; requestId?: string;
}
export interface BonusBatch {
  batchId: string; policyCode: string | null; target: string; payRunId: string | null; runNo: string | null; componentCode: string | null; currencyCode: string; employees: number; pending: number;
  consumed: number; cancelled: number; releasedAt: string; approvedBy: string; total?: number;
}

export interface HoldView {
  id: string; employmentId: string; employeeNo: string; reason: string; status: 'active' | 'released' | string; heldFromRunId: string; runNo: string; runStatus: string; payGroupId: string;
  periodStart: string; periodEnd: string; taxYear: number; crossesTaxYear: boolean; heldBy: string; heldAt: string; releasedBy: string | null; releasedAt: string | null;
  resultId: string | null; paidInRunId: string | null; paymentStatus: string | null; net?: number;
  /** S1.62b: how a release after the lock is paid (next_regular, separate_run) and the held-salary release run that pays it. */
  releaseMode?: string | null; releaseRunId?: string | null;
  /** Review S1.62 finding 7: whether the hold's company offers "pay now" (setting hrm.pay.hold_release_mode = separate_run). */
  separateRunOffered?: boolean;
}

/** S1.62b: an approved claim routed to a payment batch that no run pays yet (its approved total only with the salary class; a problem code when a run cannot pay it). */
export interface WaitingClaim {
  claimId: string; claimNo: string; employmentId: string; employeeNo: string | null; title: string | null; currencyCode: string; submittedAt: string | null; problem: string | null; approvedTotal?: number;
  /** S1.75d: what a run pays: the approved total less what the company paid to the card issuer and the travel advance used. */
  payable?: number;
}

/** S1.62b: a salary released for a separate run that no run pays yet (the held result's net only with the salary class). */
export interface WaitingHold { holdId: string; employmentId: string; employeeNo: string | null; heldRunId: string; heldRunNo: string; resultId: string; periodStart: string; net?: number }

export interface ReversalView {
  id: string; resultId: string; reason: string; approvedBy: string; reversedAt: string; employmentId: string; employeeNo: string; payRunId: string; runNo: string; payPeriodId: string;
  correctedBy: string | null;
}

export interface RunResult { id: string; employmentId: string; employeeNo: string | null; correctsResultId: string | null; net?: number }
export interface ComponentOption { id: string; code: string; kind: string; isActive?: boolean }
export interface Pending { requestId: string }
/** S1.82b: the terms of an early salary run. Share and cap are sent as the exact decimal text typed. */
export interface EarlySalaryTerms {
  releaseDate: string; sharePercent?: string; capAmount?: string; reason: string; paymentComponentId: string; recoveryComponentId: string; rule?: { conditions: unknown[] }; unitIds?: string[];
}
export interface EarlyRelease {
  id: string; employmentId: string; employeeNo: string | null; status: string; releaseDate: string; sharePercent?: number | null; capAmount?: number | null; projectedGross?: number | null;
  projectedDeductions?: number | null; projectedNet?: number | null; provisionalTax?: number | null; provisionalContributions?: number | null; amount?: number | null; balance?: number | null;
}
export interface RetroDifference { componentId: string; code: string; kind: string; paid: number; shouldBe: number; adjusted: number; difference: number }
export interface RetroPeriod { payPeriodId: string; runId: string; runNo: string; start: string; end: string; problems: { key: string; subject: string | null }[]; differences: RetroDifference[]; steps: { component: string; step: string; text: string }[] }
export interface RunRow { id: string; runNo: string; kind: string; status: string; payGroupId: string; payPeriodId: string }

export const offCycleApi = {
  retro: (payGroupId: string | null, status: string, signal?: AbortSignal) =>
    requestJson<{ items: RetroView[] }>('GET', `/api/hrm/retro-adjustment-views?status=${enc(status)}${payGroupId ? `&payGroupId=${enc(payGroupId)}` : ''}`, { signal }),
  defer: (id: string, payRunId: string, reason: string) => requestJson<Pending>('POST', `/api/hrm/retro-adjustments/${enc(id)}/defer`, { body: { payRunId, reason } }),
  cancelAdjustment: (id: string, reason: string) => requestJson<Pending>('POST', `/api/hrm/retro-adjustments/${enc(id)}/cancel`, { body: { reason } }),
  bonusPreview: (policyId: string, payPeriodId: string, asOf: string, excluded: string[]) =>
    requestJson<BonusPreview>('POST', '/api/hrm/bonus-batches/preview', { body: { policyId, payPeriodId, asOf, excludedEmploymentIds: excluded } }),
  bonusSubmit: (policyId: string, payPeriodId: string, asOf: string, excluded: string[]) =>
    requestJson<BonusPreview>('POST', '/api/hrm/bonus-batches', { body: { policyId, payPeriodId, asOf, excludedEmploymentIds: excluded } }),
  bonusBatches: (payPeriodId: string, signal?: AbortSignal) => requestJson<{ items: BonusBatch[] }>('GET', `/api/hrm/bonus-batches?payPeriodId=${enc(payPeriodId)}`, { signal }),
  holds: (status: string | null, payGroupId: string | null, signal?: AbortSignal) =>
    requestJson<{ items: HoldView[] }>('GET', `/api/hrm/salary-hold-views?${new URLSearchParams({ ...(status ? { status } : {}), ...(payGroupId ? { payGroupId } : {}) }).toString()}`, { signal }),
  hold: (runId: string, employmentId: string, reason: string) => requestJson<{ id: string }>('POST', `/api/hrm/pay-runs/${enc(runId)}/holds`, { body: { employmentId, reason } }),
  release: (holdId: string, reason: string, payNow = false) =>
    requestJson<Pending>('POST', `/api/hrm/salary-holds/${enc(holdId)}/release`, { body: payNow ? { reason, payWith: 'separate_run' } : { reason } }),
  // S1.62b: what an expense payment run and a held-salary release run of a pay group would pay.
  waitingClaims: (payGroupId: string, payPeriodId: string, signal?: AbortSignal) =>
    requestJson<{ items: WaitingClaim[]; hidden: number }>('GET', `/api/hrm/expense-payments/waiting?payGroupId=${enc(payGroupId)}&payPeriodId=${enc(payPeriodId)}`, { signal }),
  waitingHolds: (payGroupId: string, signal?: AbortSignal) =>
    requestJson<{ items: WaitingHold[]; hidden: number }>('GET', `/api/hrm/held-releases/waiting?payGroupId=${enc(payGroupId)}`, { signal }),
  reverse: (resultId: string, reason: string) => requestJson<Pending>('POST', `/api/hrm/pay-results/${enc(resultId)}/reverse`, { body: { reason } }),
  reversals: (runId: string, signal?: AbortSignal) => requestJson<{ items: ReversalView[] }>('GET', `/api/hrm/pay-result-reversal-views?runId=${enc(runId)}`, { signal }),
  workedOut: (employmentId: string, from: string, signal?: AbortSignal) =>
    requestJson<{ periods: RetroPeriod[] }>('POST', '/api/hrm/pay/retro/preview', { body: { employmentId, from }, signal }),
  // S1.52b (R-525): a page of the run's results; `next` is the offset of the following page, null at the end.
  results: (runId: string, offset: number, limit: number, search: string, signal?: AbortSignal) =>
    requestJson<{ items: RunResult[]; more?: boolean; next?: number | null }>('GET',
      `/api/hrm/pay-runs/${enc(runId)}/results?${new URLSearchParams({ limit: String(limit), offset: String(offset), ...(search ? { search } : {}) }).toString()}`, { signal }),
  earlyReleases: (runId: string, offset: number, limit: number, signal?: AbortSignal) =>
    requestJson<{ total: number; items: EarlyRelease[] }>('GET', `/api/hrm/pay-runs/${enc(runId)}/early-releases?limit=${limit}&offset=${offset}`, { signal }),
  cancelRun: (runId: string, reason: string) => requestJson<{ status: string }>('POST', `/api/hrm/pay-runs/${enc(runId)}/cancel`, { body: { reason } }),
  createRun: (body: { payGroupId: string; payPeriodId: string; kind?: string; advanceComponentId?: string; claimIds?: string[]; holdIds?: string[]; releaseComponentId?: string; employmentIds?: string[]; earlySalary?: EarlySalaryTerms }) =>
    requestJson<{ id: string; runNo?: string; members?: number }>('POST', '/api/hrm/pay-runs', { body }),
  runs: async (payGroupId: string, signal?: AbortSignal) => ({ items: await everyRow<RunRow>(`/api/hrm/pay-runs?payGroupId=${enc(payGroupId)}`, signal) }),
  components: async (companyId: string) => ({ items: await everyRow<ComponentOption>(`/api/hrm/pay-components?companyId=${enc(companyId)}`) }),
};
