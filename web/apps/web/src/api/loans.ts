// Hand-written client of the loan services (slice S1.41; FR-HRM-LON-01 to -03, -05, -07, GHR-06, FR-XM-32). The lists of loan types, loans, installments and ledger entries are the
// generated reads; everything that checks, saves or decides goes through these endpoints, which check the rules again. Texts in answers are server keys, shown through
// `useText().server(key)`. Amounts are salary-class data: an answer for a caller without that field class has no amount members, and a screen shows none. Money is written
// into the request as the exact decimal the person typed, never through a float.
import { requestJson } from './client';
import { everyRow } from './every-page';
import type { RecordPerson } from './expenses';

const enc = encodeURIComponent;

export interface LoanProblemItem { key: string; value: string | null }
export interface LoanScheduleLine {
  seq: number; payPeriodId: string | null; periodStart: string | null; periodEnd: string | null;
  principalAmount?: number; interestAmount?: number; total?: number;
}
export interface LoanPreview {
  employmentId: string; employeeNo: string;
  loanType: { id: string; code: string; kind: string };
  currencyCode: string | null; interestMethod: 'none' | 'flat' | 'reducing'; annualInterestPercent: number;
  installments: number; maxInstallments: number; requiresGuarantor: boolean;
  eligible: boolean; problems: LoanProblemItem[]; warnings: LoanProblemItem[]; startPeriodId: string | null;
  principal?: number; maxAmount?: number | null; totalInterest?: number; totalRepayable?: number; schedule?: LoanScheduleLine[];
}
export interface LoanApplied { id: string; loanNo: string; status: string; instanceId: string; employmentId: string; onBehalf: boolean }

export interface LoanInstallmentView {
  id: string; seq: number; payPeriodId: string; periodStart: string; periodEnd: string; status: 'scheduled' | 'deducted' | 'skipped' | 'settled_early' | 'held' | 'superseded' | string; recovered: boolean;
  principalAmount?: number; interestAmount?: number;
}
export interface LoanLedgerView { id: string; kind: string; txnDate: string; reference: string | null; sourceType: string | null; amount?: number }
export interface LoanDetail {
  id: string; loanNo: string; status: string; employmentId: string; employeeNo: string;
  loanType: { id: string; code: string; kind: string; nameI18n: Record<string, string> };
  currencyCode: string; interestMethod: string | null; interestRate: number; installments: number; startPeriodId: string | null; guarantorEmploymentId: string | null;
  disbursedOn: string | null; workflowInstanceId: string | null; reason: string | null; rowVersion: number;
  principal?: number; balance?: number; schedule: LoanInstallmentView[];
  /** G29: while the loan waits for its approval, the installments the approval would build; and whether the reader sees the loan only because they are asked to decide it. */
  plannedSchedule?: LoanScheduleLine[]; onlyToDecide?: boolean;
  ledger: LoanLedgerView[]; pendingReceipts: number;
  /** S1.75b: the borrower went to another company of the group; the loan carries on one of their earlier company. */
  borrowerMoved?: boolean; adjustmentNames?: { people: { userId: string; employeeNo: string }[]; periods: { id: string; start: string; end: string }[] }; transferredFromLoanId?: string | null;
}
/** S1.75c (FR-HRM-LON-04): the borrower's request to skip installments, spread the rest over a new count, or settle the rest through payroll. */
export interface LoanChangeBody { loanId: string; kind: 'skip' | 'restructure' | 'early_settlement'; skipCount?: number; newInstallments?: number; reason: string }
/** S1.100: what was done to one installment. Field rules may leave a part out. */
export interface LoanAdjustmentRow { id: string; installmentId: string; action: 'hold' | 'release' | 'move'; fromPeriodId?: string | null; toPeriodId?: string | null; reason?: string; createdAt: string; createdBy?: string }
export interface LoanAdjustBody { action: 'hold' | 'release' | 'move'; reason: string; payPeriodId?: string }
export interface LoanRequestBody { employmentId?: string; loanTypeId: string; principal: string; installments: number; startPeriodId?: string; guarantorEmploymentId?: string; reason?: string }

export interface OutstandingRow {
  loanId: string; loanNo: string; status: string; employmentId: string; employeeNo: string; companyId: string; typeCode: string; kind: string; currencyCode: string;
  installmentsLeft: number; nextDue: string | null; disbursedOn: string | null; principal?: number; balance?: number; repayable?: number;
  /** S1.75b: why the loan of a person who moved to another company is still with this one. */
  transferWaiting?: string | null;
}
export interface ReconciliationCompany {
  companyId: string; currencyCode: string; loans: number; differenceCount: number; reconciles: boolean;
  disbursed?: number; recovered?: number; outstanding?: number; expectedOutstanding?: number; scheduledPrincipalOutstanding?: number;
  differences?: { loanId: string; loanNo: string; ledgerBalance: number; scheduledPrincipal: number; difference: number }[];
}
export interface LoanTypeRow { id: string; companyId: string; code: string; nameI18n: Record<string, string>; kind: string; isActive: boolean }

/** The body of a request written as JSON with the money exactly as typed (a decimal with at most four places). */
const body = (b: LoanRequestBody) => {
  const money = /^\d+(\.\d{1,4})?$/.test(b.principal.trim()) ? b.principal.trim() : '0';
  const rest: Record<string, unknown> = { loanTypeId: b.loanTypeId, installments: b.installments };
  for (const k of ['employmentId', 'startPeriodId', 'guarantorEmploymentId', 'reason'] as const) if (b[k]) rest[k] = b[k];
  return JSON.stringify(rest).replace(/}$/, `,"principal":${money}}`);
};

export interface LoanFactRow {
  loanId: string; loanNo: string; employeeNo: string; typeCode: string; currencyCode: string; interestMethod: string | null; annualInterestPercent: number;
  openingBalance?: number; closingBalance?: number; interestCharged?: number;
}
export interface LoanFacts {
  from: string; to: string; items: LoanFactRow[];
  benchmark: { tableCode: string | null; versions: { versionId: string; validFrom: string; rows: { seq: number; rate: number | null; key: string | null }[] }[] };
}

/** S1.75b (FR-XM-30): the loans of a person who moved to another company of the group, and why one has not moved. */
export interface LoanMoveItem { loanId: string; loanNo: string; kind: string; state: string; hasGuarantor: boolean; movedToLoanId: string | null; movedToLoanNo: string | null }
export interface LoanMove { fromEmploymentId: string; toEmploymentId: string; firstDay: string; items: LoanMoveItem[]; types: { id: string; code: string; kind: string }[]; moved?: number }

export interface Named { id: string; code: string; name: Record<string, string> }

export const loansApi = {
  /** Whose the rows of a page are, a hundred at most (G29): the employee number, and the name where the reader may read it. */
  people: (ids: string[]) => requestJson<{ items: RecordPerson[] }>('GET', `/api/hrm/loans/people?ids=${ids.join('&ids=')}`),
  /** The pay parts and loan policies a type is made from, as names (gap part G2). */
  typeChoices: (companyId: string, signal?: AbortSignal) => requestJson<{ components: Named[]; policies: Named[] }>('GET', `/api/hrm/loan-types/choices?companyId=${enc(companyId)}`, { signal }),
  types: (companyId: string, signal?: AbortSignal) =>
    everyRow<LoanTypeRow>(`/api/hrm/loan-types?companyId=${enc(companyId)}`, signal).then((rows) => rows.filter((x) => x.isActive)),
  preview: (b: LoanRequestBody) => requestJson<LoanPreview>('POST', '/api/hrm/loans/preview', { rawBody: body(b) }),
  apply: (b: LoanRequestBody) => requestJson<LoanApplied>('POST', '/api/hrm/loans', { rawBody: body(b) }),
  detail: (id: string, signal?: AbortSignal) => requestJson<LoanDetail>('GET', `/api/hrm/loans/${id}/detail`, { signal }),
  cancel: (id: string) => requestJson<{ id: string; status: string }>('POST', `/api/hrm/loans/${id}/cancel`, { body: {} }),
  disburse: (id: string, v: { date: string; reference: string }) => requestJson<{ id: string; status: string }>('POST', `/api/hrm/loans/${id}/disburse`, { body: v }),
  receipt: (id: string, v: { amount?: string; fullSettlement: boolean; date: string; reference: string; reason?: string }) => {
    const money = !v.fullSettlement && v.amount && /^\d+(\.\d{1,4})?$/.test(v.amount.trim()) ? `,"amount":${v.amount.trim()}` : '';
    const text = JSON.stringify({ fullSettlement: v.fullSettlement, date: v.date, reference: v.reference, ...(v.reason ? { reason: v.reason } : {}) }).replace(/}$/, `${money}}`);
    return requestJson<{ status: string; requestId: string }>('POST', `/api/hrm/loans/${id}/receipts`, { rawBody: text });
  },
  changeRequest: (b: LoanChangeBody) => requestJson<{ id: string; loanId: string; kind: string; status: string; instanceId: string }>('POST', '/api/hrm/loan-change-requests', { body: b }),
  adjust: (loanId: string, installmentId: string, b: LoanAdjustBody) =>
    requestJson<{ loanId: string; installmentId: string; status: string; payPeriodId: string; action: string }>('POST', `/api/hrm/loans/${loanId}/installments/${installmentId}/adjust`, { body: b }),
  /** Newest first, every page of them. */
  adjustments: async (loanId: string, signal?: AbortSignal): Promise<LoanAdjustmentRow[]> => {
    const rows: LoanAdjustmentRow[] = [];
    let after: string | null = '';
    while (after !== null) {
      const page: { items: LoanAdjustmentRow[]; next: string | null } = await requestJson('GET', `/api/hrm/loan-adjustments/?loanId=${enc(loanId)}&limit=200${after ? `&after=${enc(after)}` : ''}`, { signal });
      rows.push(...page.items);
      after = page.next;
    }
    return rows.sort((a, b) => b.createdAt.localeCompare(a.createdAt));
  },
  move: (employmentId: string, signal?: AbortSignal) => requestJson<LoanMove>('GET', `/api/hrm/employments/${enc(employmentId)}/loan-transfer`, { signal }),
  moveNow: (employmentId: string, maps: { loanId: string; toLoanTypeId: string }[]) =>
    requestJson<LoanMove>('POST', `/api/hrm/employments/${enc(employmentId)}/loan-transfer`, { body: { maps } }),
  outstanding: (companyId: string, paging: { limit: number; offset: number; stayedBehind?: boolean }, signal?: AbortSignal) =>
    requestJson<{ total: number; items: OutstandingRow[] }>('GET', `/api/hrm/loan-reports/outstanding?companyId=${enc(companyId)}&stayedBehind=${paging.stayedBehind ?? false}&limit=${paging.limit}&offset=${paging.offset}`, { signal }),
  reconciliation: (companyId: string, signal?: AbortSignal) =>
    requestJson<{ companies: ReconciliationCompany[] }>('GET', `/api/hrm/loan-reports/reconciliation?companyId=${enc(companyId)}`, { signal }),
  /** S1.75d (FR-HRM-LON-06): facts for a tax professional; nothing is worked out from them. */
  benefitFacts: (companyId: string, from: string, to: string, signal?: AbortSignal) =>
    requestJson<LoanFacts>('GET', `/api/hrm/loan-reports/benefit-facts?companyId=${encodeURIComponent(companyId)}&from=${from}&to=${to}`, { signal }),
};
