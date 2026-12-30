// Hand-written client of the provident fund, the liability accruals and the total rewards statements (slice S1.44b Build items 5 to 7; FR-HRM-CMP-04, CMP-06, CMP-07, GHR-06, FR-XM-32).
// Amounts are the server's numbers shown through the money formatter and never worked out here; a person without the salary class gets no amount. A withdrawal, an adjustment or a profit allocation
// is asked for and answers "pending" until a second person approves it.
import { requestJson, send, problemOf } from './client';

const enc = encodeURIComponent;

export const ENTRY_KINDS = ['withdrawal', 'payout', 'adjustment'] as const;
export type EntryKind = (typeof ENTRY_KINDS)[number];
export const LIABILITY_KINDS = ['gratuity', 'leave_encashment'] as const;

export interface FundAccount {
  id: string; companyId: string; employmentId: string; employeeNo: string | null; name: string | null; schemeCode: string; openedOn: string; closedOn: string | null;
  currencyCode: string; status: 'active' | 'closed'; rowVersion: number; balance?: number;
  /** Only for an open account of somebody who moved to another company: why it has not gone along yet (S1.83f). */
  transfer?: string;
}
export interface FundEntryRow { id: string; date: string; kind: string; amount: number | null; reference: string | null }
export interface FundStatement {
  accountId: string; companyId: string; employmentId: string; employeeNo: string; name: string; schemeCode: string; currencyCode: string; status: string; from: string; to: string;
  moneyVisible: boolean; opening: number | null; closing: number | null; entries: FundEntryRow[]; totals: { kind: string; amount: number }[];
}
/** Amounts are null for whoever may not read them of this person; a total is null when one is (S1.92). */
export interface Share { accountId: string; employmentId: string; balance: number | null; amount: number | null }
/** An account with money on the day that is closed now: it gets no profit (R-2650). */
export interface LeftOut { accountId: string; employeeNo: string; name: string; balance: number | null; currencyCode: string }
/** G29: the profit of this scheme that was shared for the same day before. */
export interface SharedBefore { on: string; rate: string; accounts: number }
export interface AllocationPreview { leftOut?: LeftOut[]; earlier?: SharedBefore[]; companyId: string; schemeCode: string; ratePercent: number; date: string; accounts: number; shares: Share[]; total: number | null }
export interface AllocationInput { companyId: string; schemeCode: string; ratePercent: number; date: string; reason: string | null }
export interface EntryInput { kind: EntryKind; amount: number; date: string; reason: string | null }

export interface RunKind { kind: string; hasCalculator: boolean; employees: number; added: number; corrected: number; unchanged: number; notConfigured: number; items: { employmentId: string | null; status: string; reason: string }[] }
export interface RunResult { payPeriodId: string; companyId: string; periodEnd: string; preview: boolean; kinds: RunKind[] }
export interface SummaryRow { payPeriodId: string; periodEnd: string | null; kind: string; currencyCode: string; rows: number; people: number; movement: number | null }
export interface Summary { companyId: string; summary: SummaryRow[]; kindsWithoutRule: string[] }
export interface AccrualRow {
  id: string; employmentId: string; employeeNo: string | null; name: string | null; payPeriodId: string; kind: string; seq: number; currencyCode: string; reversesAccrualId: string | null; live: boolean;
  balance?: number; movement?: number;
}

export interface Line { code?: string; name?: string; name_ur?: string; amount: number }
export interface Rewards {
  employmentId: string; employeeNo: string; name: string; year: number; currencyCode: string; from: string | null; to: string | null;
  sections: {
    pay: { gross: number; deductions: number; net: number; employer_cost: number; periods: number; earnings: Line[]; deduction_lines: Line[]; employer_lines: Line[]; others: Line[] };
    benefits: { code: string; name: string; name_ur: string; periods: number; employee_premium: number; employer_premium: number }[];
    provident_fund: { scheme: string; currency: string; opening: number; employee: number; employer: number; profit: number; other: number; closing: number }[];
    liabilities: { kind: string; balance: number; currency: string }[];
    hidden: string[];
  };
}

const post = <T,>(path: string, body?: unknown) => requestJson<T>('POST', path, { body });

/** A document of the server (a PDF) as a blob, or the server's refusal. */
async function file(path: string): Promise<Blob> {
  const response = await send('GET', path);
  if (!response.ok) throw await problemOf(response);
  return response.blob();
}

export const fundApi = {
  accounts: (companyId: string, signal?: AbortSignal) => requestJson<{ accounts: FundAccount[] }>('GET', `/api/hrm/pf/accounts?companyId=${enc(companyId)}`, { signal }),
  mine: (signal?: AbortSignal) => requestJson<{ accounts: FundAccount[] }>('GET', '/api/hrm/my/provident-fund', { signal }),
  open: (employmentId: string, schemeCode: string) => post<{ id: string }>('/api/hrm/pf/accounts', { employmentId, schemeCode }),
  close: (id: string) => post<unknown>(`/api/hrm/pf/accounts/${enc(id)}/close`, {}),
  statement: (id: string, signal?: AbortSignal) => requestJson<FundStatement>('GET', `/api/hrm/pf/accounts/${enc(id)}/statement`, { signal }),
  statementFile: (id: string, language: string) => file(`/api/hrm/pf/accounts/${enc(id)}/statement/file?language=${enc(language)}`),
  request: (id: string, i: EntryInput) => post<{ requestId: string }>(`/api/hrm/pf/accounts/${enc(id)}/entries`, i),
  preview: (i: AllocationInput) => post<AllocationPreview>('/api/hrm/pf/allocations', { ...i, preview: true }),
  allocate: (i: AllocationInput) => post<{ requestId: string; accounts: number; total: number | null }>('/api/hrm/pf/allocations', i),

  accrue: (payPeriodId: string, kind: string | null, preview: boolean) => post<RunResult>('/api/hrm/liabilities/accrue', { payPeriodId, kind, preview }),
  summary: (companyId: string, signal?: AbortSignal) => requestJson<Summary>('GET', `/api/hrm/liabilities/summary?companyId=${enc(companyId)}`, { signal }),
  accruals: (companyId: string, payPeriodId: string | null, signal?: AbortSignal) =>
    requestJson<{ accruals: AccrualRow[] }>('GET', `/api/hrm/liabilities?companyId=${enc(companyId)}${payPeriodId ? `&payPeriodId=${enc(payPeriodId)}` : ''}`, { signal }),

  rewards: (employmentId: string, year: number, signal?: AbortSignal) => requestJson<Rewards>('GET', `/api/hrm/rewards/${enc(employmentId)}/${year}`, { signal }),
  rewardsFile: (employmentId: string, year: number, language: string) => file(`/api/hrm/rewards/${enc(employmentId)}/${year}/file?language=${enc(language)}`),
  myRewards: (signal?: AbortSignal) => requestJson<{ employments: { id: string; employeeNo: string; companyId: string }[]; years: number[] }>('GET', '/api/hrm/my/rewards', { signal }),
};
