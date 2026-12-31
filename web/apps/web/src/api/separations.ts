// Hand-written client of separations, alumni and the probation outcome (slice S1.25b; FR-HRM-ONB-03, -06, -12, -13, -14, FR-XM-29). The employee's resignation page, HR's list and detail, the exit data,
// the withdrawal of an accepted separation, the proposed letters, the alumni list and the probation reviews go through these endpoints, which check access again. Texts in answers are server keys.
import { requestJson } from './client';

export type SeparationStatus = 'submitted' | 'accepted' | 'rejected' | 'withdrawn' | 'completed';
export const SEPARATION_STATUSES: readonly SeparationStatus[] = ['submitted', 'accepted', 'rejected', 'withdrawn', 'completed'];
export type ProbationStatus = string;
export type ProbationOutcome = 'confirm' | 'extend' | 'not_confirm';
export const PROBATION_OUTCOMES: readonly ProbationOutcome[] = ['confirm', 'extend', 'not_confirm'];

export interface Separation {
  id: string; companyId: string; employmentId: string; employeeNo: string; employeeName: string | null; kind: string; status: SeparationStatus; submittedOn: string; noticePeriodDays: number;
  requestedLastDay: string | null; lastWorkingDay: string | null; noticeShortfallDays: number | null; shortfallWaivedReason: string | null; exitReasonCode: string | null;
  isRehireEligible: boolean | null; rehireNote: string | null; reasonNote: string | null; workflowInstanceId: string | null; acceptedAt: string | null; completedAt: string | null;
  mine: boolean; reversePending: boolean; rowVersion: number;
}
export interface SeparationPage { items: Separation[]; total: number }
export interface OpenItem {
  source: string; key: string; titleKey: string; title: Record<string, string> | null; detail: string | null; link: string | null; blocking: boolean; dueDate: string | null;
}
export interface OpenItems { employmentId: string; separationId: string | null; lastWorkingDay: string | null; items: OpenItem[]; complete: boolean }
export interface ProposedLetter { letterType: string; label: Record<string, string>; draftLetterId: string | null }
export interface SeparationDetail { separation: Separation; openItems: OpenItems | null; letters: ProposedLetter[]; leaverSignIn?: LeaverSignIn | null }
/** Until which day the person who left may sign in for their settlement, payslips and tax certificates (G24); absent when the company gives none. */
export interface LeaverSignIn { until: string | null; open: boolean; mayEnd: boolean }
export interface Catalogue { kinds: string[]; exitReasons: { code: string; label: Record<string, string> }[] }

export interface ResignBody { requestedLastDay?: string; exitReasonCode?: string; note?: string }
export interface RecordBody { employmentId: string; kind: string; lastWorkingDay?: string; exitReasonCode?: string; note?: string; submittedOn?: string }
export interface ExitDataBody { exitReasonCode: string | null; isRehireEligible: boolean | null; rehireNote: string | null; waiveShortfallReason?: string | null; rowVersion: number }

export interface Probation {
  id: string; companyId: string; employmentId: string; employeeNo: string; employeeName: string | null; startDate: string; endDate: string; extendedTo: string | null; due: string; status: ProbationStatus;
  decisionDate: string | null; proposedOutcome: ProbationOutcome | null; proposedExtensionTo: string | null; proposalComments: string | null; proposedAt: string | null; workflowInstanceId: string | null;
  waiting: boolean; rowVersion: number; sentBack?: boolean; reviewForm?: ReviewForm | null;
}
/** G30: the form of a probation review; no answer and no mark is in here. */
export interface ReviewForm {
  required: boolean; name: Record<string, string>; responseId: string | null; status: 'not_started' | 'draft' | 'sent' | 'signed'; complete: boolean; hrOpen: boolean; sentAt: string | null;
  /** The reader writes the manager's part and signs it with the proposal, which names the version read (R-3703). */
  mine?: boolean; rowVersion?: number | null;
}
export interface ProbationPage { items: Probation[]; total: number }
export interface ProposalBody { outcome: ProbationOutcome; extendTo: string | null; comments: string | null; rowVersion: number; formRowVersion: number | null }

const enc = encodeURIComponent;
const query = (values: Record<string, string | number | boolean | undefined>) => {
  const q = Object.entries(values).filter(([, v]) => v !== undefined && v !== '' && v !== false).map(([k, v]) => `${k}=${enc(String(v))}`).join('&');
  return q ? `?${q}` : '';
};

export interface ListFilter { status?: string; kind?: string; search?: string; page?: number; pageSize?: number }

export const separationsApi = {
  catalogue: (signal?: AbortSignal) => requestJson<Catalogue>('GET', '/api/hrm/separation-catalogue', { signal }),
  mine: async (signal?: AbortSignal): Promise<Separation | null> => (await requestJson<{ separation: Separation | null }>('GET', '/api/hrm/my/separation', { signal })).separation,
  /** An employee's own resignation (the employment is implicit; 202 answers the view). */
  resign: (body: ResignBody) => requestJson<Separation>('POST', '/api/hrm/separations', { body }),
  /** A waiting resignation is withdrawn through the kernel's approval endpoint. */
  withdraw: (instanceId: string, reason: string) => requestJson<unknown>('POST', `/api/wf/instances/${enc(instanceId)}/withdraw`, { body: { reason } }),
  list: (filter: ListFilter, signal?: AbortSignal) => requestJson<SeparationPage>('GET', '/api/hrm/separations' + query({ pageSize: 25, ...filter }), { signal }),
  alumni: (filter: ListFilter, signal?: AbortSignal) => requestJson<SeparationPage>('GET', '/api/hrm/alumni' + query({ pageSize: 25, ...filter }), { signal }),
  get: (id: string, signal?: AbortSignal) => requestJson<SeparationDetail>('GET', `/api/hrm/separations/${enc(id)}`, { signal }),
  record: (body: RecordBody) => requestJson<Separation>('POST', '/api/hrm/separations', { body }),
  exitData: (id: string, body: ExitDataBody) => requestJson<Separation>('PUT', `/api/hrm/separations/${enc(id)}/exit-data`, { body }),
  /** Asks to withdraw an accepted separation; a second person approves (answers 202). */
  reverse: (id: string, reason: string, rowVersion: number) => requestJson<unknown>('POST', `/api/hrm/separations/${enc(id)}/reverse`, { body: { reason, rowVersion } }),
  endSignIn: (id: string) => requestJson<LeaverSignIn>('POST', `/api/hrm/separations/${enc(id)}/end-sign-in`, { body: {} }),
  draftLetter: (id: string, letterType: string) => requestJson<{ letterId: string; status: string }>('POST', `/api/hrm/separations/${enc(id)}/letters/${enc(letterType)}`, { body: {} }),
  probations: (filter: { status?: string; waiting?: boolean; page?: number; pageSize?: number }, signal?: AbortSignal) => requestJson<ProbationPage>('GET', '/api/hrm/probations' + query({ pageSize: 25, ...filter }), { signal }),
  propose: (id: string, body: ProposalBody) => requestJson<unknown>('POST', `/api/hrm/probations/${enc(id)}/proposal`, { body }),
  reviewForm: async (id: string, signal?: AbortSignal) => (await requestJson<{ reviewForm: ReviewForm | null }>('GET', `/api/hrm/probations/${enc(id)}/review-form`, { signal })).reviewForm,
  /** `anew`: HR begins a form of its own in place of somebody else's draft (R-3703). */
  startReviewForm: async (id: string, anew = false) => (await requestJson<{ responseId: string }>('POST', `/api/hrm/probations/${enc(id)}/review-form${anew ? '?anew=true' : ''}`, { body: {} })).responseId,
};
