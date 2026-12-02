// Hand-written client of the S1.54d services (slice S1.54 part d; FR-HRM-PAY-17 to -20, FR-XM-32, GHR-06): company-level funds (a year's base, its approval, lock and reversal, the
// worker list and the payable report), tax elections and the recorded taxpayer class. Every figure is the server's: amounts arrive as exact decimal strings and are shown through the
// money formatter, never worked out here. A salary-class amount the person may not read arrives as null (never a zero).
import { requestJson } from './client';

const enc = encodeURIComponent;
const query = (values: Record<string, string | number | boolean | null | undefined>): string => {
  const parts = Object.entries(values).filter(([, v]) => v !== null && v !== undefined && v !== '').map(([k, v]) => `${k}=${enc(String(v))}`);
  return parts.length === 0 ? '' : `?${parts.join('&')}`;
};

export const FUND_STATUSES = ['draft', 'approved', 'locked', 'reversed', 'cancelled'] as const;

export interface FundYear {
  id: string; companyId: string; fundCode: string; periodStart: string; periodEnd: string; baseKind: string; baseAmount: string; currencyCode: string; baseSource: string; fileIds: string[];
  status: string; enteredBy: string; approvedBy: string | null; approvedAt: string | null; rate: string | null; liability: string | null; distributed: string | null; undistributed: string | null;
  eligibleWorkers: number | null; lockedAt: string | null; accountingEventId: string | null; reversedAt: string | null; reverseReason: string | null; rowVersion: number;
}
export interface FundDetail { row: FundYear; shares: { region: string; share: string; amount: string }[]; steps: string[]; canApprove: boolean }
export interface FundWorker { employmentId: string; employeeNo: string | null; region: string | null; serviceDays: number; eligible: boolean; reason: string | null; wages: string | null; share: string | null; currencyCode: string }
export interface PayableRow { id: string; fundCode: string; periodStart: string; periodEnd: string; status: string; region: string | null; amount: string; liability: string | null; currencyCode: string }
export interface FundInput { companyId: string; fundCode: string; periodStart: string; periodEnd: string; baseKind: string; baseAmount: string; currencyCode: string; baseSource: string; fileIds: string[]; rowVersion?: number }

export interface ElectionYear { taxYear: number; taxableIncome: string | null; tax: string | null }
export interface Election {
  id: string; companyId: string; employmentId: string; employeeNo: string | null; taxYear: number; kind: string; status: string; currencyCode: string; fileIds: string[]; note: string | null;
  createdBy: string; createdAt: string; decidedAt: string | null; decisionReason: string | null; canDecide: boolean; amountsShown: boolean; years: ElectionYear[];
}
export interface ElectionInput { taxYear: number; kind: string; fileIds: string[]; note: string | null; years: { taxYear: number; taxableIncome: string; tax: string | null }[] }
export interface ClassRecord {
  id: string; employmentId: string; employeeNo: string | null; taxYear: number; classCode: string; basis: string; current: boolean; amountsShown: boolean;
  salaryIncome: string | null; otherIncome: string | null; salaryShare: string | null; threshold: string; comparison: string; currencyCode: string; createdAt: string;
}

const funds = '/api/hrm/company-funds';
export const fundsApi = {
  list: (companyId: string, signal?: AbortSignal) => requestJson<{ items: FundYear[] }>('GET', `${funds}${query({ companyId })}`, { signal }),
  get: (id: string, signal?: AbortSignal) => requestJson<FundDetail>('GET', `${funds}/${enc(id)}`, { signal }),
  workers: (id: string, page: number, signal?: AbortSignal) => requestJson<{ total: number; items: FundWorker[] }>('GET', `${funds}/${enc(id)}/workers${query({ page, pageSize: 50 })}`, { signal }),
  payable: (companyId: string, signal?: AbortSignal) => requestJson<{ items: PayableRow[] }>('GET', `${funds}/payable${query({ companyId })}`, { signal }),
  create: (input: FundInput) => requestJson<FundDetail>('POST', funds, { body: input }),
  change: (id: string, input: FundInput) => requestJson<FundDetail>('PUT', `${funds}/${enc(id)}`, { body: input }),
  act: (id: string, action: 'approve' | 'recalculate' | 'return' | 'lock' | 'reverse' | 'cancel', reason?: string) =>
    requestJson<FundDetail>('POST', `${funds}/${enc(id)}/${action}`, { body: reason === undefined ? {} : { reason } }),
};

export const electionsApi = {
  queue: (companyId: string, taxYear: number | null, signal?: AbortSignal) => requestJson<{ items: Election[] }>('GET', `/api/hrm/tax-election-queue${query({ companyId, taxYear })}`, { signal }),
  record: (employmentId: string, input: ElectionInput) => requestJson<Election>('POST', `/api/hrm/employments/${enc(employmentId)}/tax-elections`, { body: input }),
  decide: (id: string, decision: 'verify' | 'reject', reason: string | null) => requestJson<Election>('POST', `/api/hrm/tax-elections/${enc(id)}/decide`, { body: { decision, reason } }),
  withdraw: (id: string) => requestJson<Election>('POST', `/api/hrm/tax-elections/${enc(id)}/withdraw`, { body: {} }),
  classes: (companyId: string, signal?: AbortSignal) => requestJson<{ items: ClassRecord[] }>('GET', `/api/hrm/pay/tax/classes${query({ companyId })}`, { signal }),
  evaluate: (companyId: string) => requestJson<{ items: { employmentId: string; employeeNo: string | null; classCode?: string; problem?: string }[] }>('POST', '/api/hrm/pay/tax/classes/evaluate', { body: { companyId } }),
};
