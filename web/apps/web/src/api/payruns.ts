// Hand-written client of the payroll run stages (slice S1.38c; FR-HRM-PAY-10 to PAY-15, GHR-06): summary, validation, flags, variance, review, lock, reopen and close.
// Every stage move is decided by the server and answered as confirmed; the screens never assume a stage (spec 13 STA-06). Amounts arrive as JSON numbers of at most four
// decimals and are shown through the money formatter as exact decimal strings, never calculated here. A salary-class amount the person may not read is absent from the answer.
import { requestJson } from './client';

const enc = encodeURIComponent;
const runUrl = (id: string, tail = '') => `/api/hrm/pay-runs/${enc(id)}${tail}`;

export type RunStatus = 'draft' | 'calculating' | 'calculated' | 'validated' | 'in_review' | 'approved' | 'locked' | 'paid' | 'posted' | 'closed' | 'cancelled' | string;
export interface StageEntry { stage: string; at?: string; by?: string; reason?: string; [key: string]: unknown }
export interface LaneState { jobRunId: string; status: string; progressPct?: number; attempt?: number; error?: string | null }
export interface Calculation { requestId: string; stage: string; running: boolean; employees: number; calculated: number; incomplete: number; waiting: number; percent: number; lanes: LaneState[] }
export interface IncompleteEmployee { employmentId: string; problems: { key: string; subject?: string | null }[] }

export interface RunSummary {
  id: string; runNo: string; companyId: string; payGroupId: string; payPeriodId: string; kind: string; currencyCode: string; status: RunStatus;
  employeeCount: number | null; stageLog: StageEntry[]; rowVersion: number; snapshotTakenAt: string | null;
  totalGross?: number | null; totalNet?: number | null; totalEmployer?: number | null;
  employees: Record<string, number>; incomplete?: IncompleteEmployee[]; notEligible?: { employmentId: string }[]; calculation?: Calculation;
}

export interface FlagItem { employmentId: string; employeeNo: string | null; status: string; flags: string[]; open: string[]; accepted: string[]; approved?: string[]; blocking: boolean; excludedAs: string | null; /** Months payroll locked without the employee (S1.87). */ lockedMonths?: { start: string; end: string }[]; /** Pay parts no word of the tax rule says anything about (G6). */ taxWordParts?: string[] }
/** People of the company in no pay group, whom no run holds (G6); null where the run does not ask. */
export interface OutsidePeople { total: number; items: { employmentId: string; employeeNo: string; hasSalary: boolean }[] }
/** The number of claims, and those the reader may see. */
export interface ClaimsLeftOut { total: number; items: { source: string; claimNo: string; employeeNo: string }[] }
export interface FlagsAnswer { /** Claims that wait for this month although the run leaves the person out (R-3539). */ claimsLeftOut?: ClaimsLeftOut; runId: string; runNo: string; status: RunStatus; counts: Record<string, { raised: number; accepted: number }>; blocking: number; excluded: number; total: number; items: FlagItem[]; outside?: OutsidePeople | null }
export interface ValidateAnswer { id: string; status: RunStatus; passed: boolean; employees: number; blocking: number; warningsOpen: number; accepted: number; flags: Record<string, { raised: number; accepted: number }> }

export interface VarianceComponent { componentId: string; code: string; kind: string; current: number; previous: number; difference: number; percent: number | null; cause: string | null }
export interface VarianceEmployee {
  employmentId: string; employeeNo: string | null; resultId: string | null; previousResultId: string | null; gross: number; previousGross: number; net: number; previousNet: number;
  difference: number; percent: number | null; alreadyPaid?: number; previousAlreadyPaid?: number; causes: string[]; components: VarianceComponent[];
}
export interface VarianceAnswer {
  runId: string; runNo: string; status: RunStatus; currencyCode: string; compareTo: { id: string; runNo: string; payPeriodId: string; status: string } | null;
  totals?: { net: number; previousNet: number; difference: number; percent: number | null; gross: number; previousGross: number; alreadyPaid?: number }; total: number; changed?: number; employees: VarianceEmployee[];
  /** S1.82b (R-2302): what the run takes off per person, when there is no earlier run to compare with. */
  earlyPaid?: { total: number; alreadyPaid: number; employees: { employmentId: string; employeeNo: string | null; resultId: string; alreadyPaid: number }[] };
}

export interface ReviewAnswer { runId: string; status: RunStatus; instanceId: string | null; reviewedAt: string | null; reviewedBy: string | null; dualApproval: boolean | null; documentHash: string | null; document: Record<string, unknown> | null }

export interface TraceAnswer { resultId: string; payRunId: string; employmentId: string; engineVersion: string; traceHash: string; trace: unknown }

export type FlagAction = 'exclude' | 'include' | 'accept';
/** What a person does on the flags table: the three server actions, and approve (S1.54b), which the server receives as accept of an approval flag. */
export type FlagChoice = FlagAction | 'approve';
export interface ResolveBody { action: FlagAction; employmentIds: string[]; flag?: string; reason?: string }

export const payRunApi = {
  // The stage log is a list of entries; a run whose log was never written (or is not a list) shows an empty one rather than failing the page.
  summary: async (id: string, signal?: AbortSignal): Promise<RunSummary> => {
    const run = await requestJson<RunSummary>('GET', runUrl(id, '/summary'), { signal });
    return { ...run, stageLog: Array.isArray(run.stageLog) ? run.stageLog : [], employees: run.employees ?? {} };
  },
  create: (payGroupId: string, payPeriodId: string) => requestJson<{ id: string; runNo?: string }>('POST', '/api/hrm/pay-runs', { body: { payGroupId, payPeriodId } }),
  /** `accept`: the reason for locking the attendance with days not processed or exceptions open (S1.86b, R-2420); without it the server refuses such a period. */
  calculate: (id: string, accept: string | null) => requestJson<unknown>('POST', runUrl(id, '/calculate'), { body: accept === null ? {} : { acceptOpenItems: true, reason: accept } }),
  recalculate: (id: string, freshSnapshot: boolean, accept: string | null) => requestJson<unknown>('POST', runUrl(id, '/recalculate'), { body: { freshSnapshot, ...(accept === null ? {} : { acceptOpenItems: true, reason: accept }) } }),
  cancelCalculation: (id: string) => requestJson<unknown>('POST', runUrl(id, '/cancel-calculation')),
  validate: (id: string) => requestJson<ValidateAnswer>('POST', runUrl(id, '/validate')),
  flags: (id: string, flag: string | null, signal?: AbortSignal) => requestJson<FlagsAnswer>('GET', runUrl(id, `/flags${flag ? `?flag=${enc(flag)}` : ''}`), { signal }),
  resolve: (id: string, body: ResolveBody) => requestJson<unknown>('POST', runUrl(id, '/flags/resolve'), { body }),
  variance: (id: string, limit: number, signal?: AbortSignal) => requestJson<VarianceAnswer>('GET', runUrl(id, `/variance?limit=${limit}`), { signal }),
  review: (id: string, comment: string) => requestJson<unknown>('POST', runUrl(id, '/review'), { body: comment.trim() ? { comment: comment.trim() } : {} }),
  reviewDocument: (id: string, signal?: AbortSignal) => requestJson<ReviewAnswer>('GET', runUrl(id, '/review'), { signal }),
  lock: (id: string) => requestJson<unknown>('POST', runUrl(id, '/lock')),
  reopen: (id: string, reason: string) => requestJson<{ status?: string; requestId?: string }>('POST', runUrl(id, '/reopen'), { body: { reason } }),
  close: (id: string) => requestJson<{ status: string; openedPeriodId?: string | null }>('POST', runUrl(id, '/close')),
  trace: (resultId: string, signal?: AbortSignal) => requestJson<TraceAnswer>('GET', `/api/hrm/pay-results/${enc(resultId)}/trace`, { signal }),
};
