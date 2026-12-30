// Hand-written client of the increment cycles (slice S1.44a; FR-HRM-CMP-02, GHR-06, FR-XM-32): cycles with their budget position, proposals, the manager's recommendation, HR's review and the
// bulk application. Every amount is the server's number, shown through the money formatter and never worked out here; a person without the salary class gets no amount at all.
import { fromJson, toJson, type FormValues } from '@erp/engine';
import { requestJson, sendText } from './client';
import type { RuleConditions } from './engagement';

const base = '/api/hrm/comp';
const enc = encodeURIComponent;
/** The budget is typed and corrected here (S1.97), so it travels as the digits the server wrote or the person typed. */
const DECIMALS: ReadonlySet<string> = new Set(['amount', 'budgetAmount', 'percent']);
async function exact<T>(method: string, path: string, options: { body?: unknown; signal?: AbortSignal | undefined } = {}): Promise<T> {
  return fromJson<T>(await sendText(method, path, options.body === undefined ? undefined : toJson(options.body as FormValues, DECIMALS), options.signal) || '{}', DECIMALS);
}

export const CYCLE_STATUSES = ['draft', 'open', 'in_review', 'approved', 'applied', 'closed'] as const;
export type CycleStatus = (typeof CYCLE_STATUSES)[number];
export const PROPOSAL_STATUSES = ['proposed', 'recommended', 'hr_reviewed', 'approved', 'rejected', 'applied'] as const;
export type ProposalStatus = (typeof PROPOSAL_STATUSES)[number];

/** The cycle's moves; the server says which are allowed from a status. */
export type CycleAction = 'open' | 'review' | 'reopen' | 'finalize' | 'close';

export interface Budget { amount: string | null; committed: number; inApproval: number; recommended: number; left: number | null; over: boolean }
/** The suggested raise in percent for each final rating of a review (the server only suggests it). */
export interface Guidelines { ratings?: { rating: string; percent: string | number }[] }
/** A review cycle by name, with the ratings its form can give. */
export interface ReviewChoice { id: string; name: string; ratings: string[] }
export interface Cycle {
  id: string; companyId: string; name: string; effectiveDate: string; status: CycleStatus; currencyCode: string; basisComponentId: string | null; reviewCycleId: string | null;
  eligibilityRule?: { conditions?: RuleConditions['conditions'] }; guidelines?: Guidelines; exceptionApproved: boolean; exceptionReason: string | null; proposalCounts: Record<string, number>; budget?: Budget; rowVersion: number;
}
export interface Proposal {
  id: string; cycleId: string; employmentId: string; employeeNo: string | null; name: string | null; status: ProposalStatus; rating: string | null; /** The rating in force, when it is another one than the proposal was made with. */ ratingInForce?: string | null; notes: string | null;
  currentAmount?: number; proposedAmount?: number; proposedPercent?: number | null; raise?: number; compaRatio?: number | null; suggestedPercent?: number | null; rowVersion: number;
}
export interface ApplyResult { proposalId: string; employmentId: string; outcome: 'applied' | 'pending' | 'failed'; error: string | null; requestId: string | null }
export interface ApplyAnswer { cycleId: string; status: CycleStatus; applied: number; pending: number; failed: number; results: ApplyResult[] }
export interface GenerateAnswer { cycleId: string; preview: boolean; eligible: number; added: number; alreadyIn: number; skipped: { employmentId: string; employeeNo: string; reason: string }[] }
export interface CycleInput {
  companyId: string; name: string; effectiveDate: string; budgetAmount: string | null; basisComponentId: string; eligibilityRule: { conditions: RuleConditions['conditions'] }; guidelines: Guidelines; reviewCycleId: string | null;
}
/** What a correction sends: only what was changed (S1.97, R-2945); the server keeps the rest. */
export type CycleChange = Partial<Omit<CycleInput, 'companyId' | 'budgetAmount'>> & { budgetAmount?: string };
export interface Component { id: string; code: string }

const post = <T,>(path: string, body?: unknown) => requestJson<T>('POST', path, { body });

export const incrementApi = {
  cycles: (companyId: string, signal?: AbortSignal) => exact<{ cycles: Cycle[]; basisComponents?: Component[]; reviewCycles?: ReviewChoice[] }>('GET', `${base}/increment-cycles?companyId=${enc(companyId)}`, { signal }),
  cycle: (id: string, signal?: AbortSignal) => exact<Cycle>('GET', `${base}/increment-cycles/${enc(id)}`, { signal }),
  proposals: (id: string, signal?: AbortSignal) => requestJson<{ proposals: Proposal[] }>('GET', `${base}/increment-cycles/${enc(id)}/proposals`, { signal }),
  create: (input: CycleInput) => exact<{ id: string }>('POST', `${base}/increment-cycles`, { body: input }),
  change: (id: string, body: CycleChange) => exact<unknown>('PUT', `${base}/increment-cycles/${enc(id)}`, { body }),
  move: (id: string, action: CycleAction) => post<{ status: CycleStatus }>(`${base}/increment-cycles/${enc(id)}/move`, { action }),
  generate: (id: string, preview: boolean) => post<GenerateAnswer>(`${base}/increment-cycles/${enc(id)}/generate`, { preview }),
  exception: (id: string, reason: string) => post<unknown>(`${base}/increment-cycles/${enc(id)}/exception`, { reason }),
  apply: (id: string) => post<ApplyAnswer>(`${base}/increment-cycles/${enc(id)}/apply`),
  recommend: (id: string, percent: number | null, amount: number | null, notes: string) =>
    post<unknown>(`${base}/increment-proposals/${enc(id)}/recommend`, { proposedPercent: percent, proposedAmount: amount, notes: notes || null }),
  review: (id: string, decision: 'send' | 'return') => post<unknown>(`${base}/increment-proposals/${enc(id)}/review`, { decision }),
};
