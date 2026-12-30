// Client of travel requests and corporate card statements (slice S1.75d; FR-HRM-EXP-04, FR-HRM-EXP-08, FR-XM-32, GHR-06). Amounts are exact decimals, read and written as in api/expenses.
import { decimalJson, exactJson, type RecordPerson } from './expenses';
import { requestJson, sendText } from './client';
import { everyRow } from './every-page';

const enc = encodeURIComponent;
const get = async <T>(path: string, signal?: AbortSignal): Promise<T> => exactJson<T>(await sendText('GET', path, undefined, signal));
const send = async <T>(method: string, path: string, body?: unknown): Promise<T> => exactJson<T>((await sendText(method, path, body === undefined ? undefined : decimalJson(body))) || '{}');

export type TripStatus = 'draft' | 'submitted' | 'approved' | 'rejected' | 'cancelled' | 'closed';
export type TravelMode = 'air' | 'rail' | 'road' | 'sea' | 'other';
export const MODES: TravelMode[] = ['air', 'rail', 'road', 'sea', 'other'];
export interface TripLeg { fromPlace: string; toPlace: string; travelOn: string; mode: TravelMode; notes?: string | null }
export interface TripBody { employmentId?: string; purpose: string; startDate: string; endDate: string; estimatedCost: string; advanceRequested?: string; legs: TripLeg[]; rowVersion?: number; submit?: boolean }
export interface TripEntry { kind: 'paid' | 'applied' | 'returned' | 'written_off'; amount: string | null; entryDate: string; reference: string | null; claimId: string | null }
export interface TripClaim { id: string; claimNo: string; status: string; approvedTotal: string | null; advanceApplied: string | null }
export interface TripView {
  id: string; requestNo: string; status: TripStatus; employmentId: string; employeeNo: string | null; purpose: string; startDate: string; endDate: string; currencyCode: string; hasAdvance: boolean;
  amountsHidden: boolean; estimatedCost: string | null; advanceRequested: string | null; advanceApproved: string | null; advanceOpen: string | null; submittedAt: string | null; instanceId: string | null;
  returned: boolean; canEdit: boolean; canDecide: boolean; canSettle: boolean;
  /** Whether the caller may record the payout: not whoever approved the advance (R-3349). */
  canPayOut: boolean; rowVersion: number; legsHidden: boolean; legs: TripLeg[]; entries: TripEntry[]; claims: TripClaim[];
  /** G29: a write-off of what is left waits for a second person. */
  writeOffWaiting?: boolean;
}
export interface TripRow { id: string; requestNo: string; employmentId: string; purpose: string; startDate: string; endDate: string; currencyCode: string; status: TripStatus }

const T = '/api/hrm/travel-requests';
export const travelApi = {
  /** Whose the rows of a page are, a hundred at most (G29): the employee number, and the name where the reader may read it. */
  people: (ids: string[]) => requestJson<{ items: RecordPerson[] }>('GET', `/api/hrm/travel-requests/people?ids=${ids.join('&ids=')}`),
  detail: (id: string, signal?: AbortSignal) => get<TripView>(`${T}/${enc(id)}/details`, signal),
  create: (body: TripBody) => send<{ id: string; requestNo: string; status: TripStatus }>('POST', T, body),
  update: (id: string, body: TripBody) => send<{ id: string; requestNo: string; status: TripStatus }>('PUT', `${T}/${enc(id)}/draft`, body),
  cancel: (id: string) => send<TripView>('POST', `${T}/${enc(id)}/cancel`, {}),
  close: (id: string) => send<TripView>('POST', `${T}/${enc(id)}/close`, {}),
  allow: (id: string, amount: string) => send<TripView>('POST', `${T}/${enc(id)}/advance-decision`, { amount }),
  record: (id: string, body: { kind: 'paid' | 'returned'; amount: string; date: string; reference: string }) => send<TripView>('POST', `${T}/${enc(id)}/advance-entries`, body),
  writeOff: (id: string, reason: string) => send<{ requestId: string }>('POST', `${T}/${enc(id)}/advance-write-off`, { reason }),
  /** The approved trips of one person that a claim can settle. */
  open: async (employmentId: string, signal?: AbortSignal) =>
    (await everyRow<TripRow>(`${T}?status=approved&employmentId=${enc(employmentId)}&sort=-requestNo`, signal, exactJson)).filter((r) => r.employmentId === employmentId),
};

export type PaidBy = 'company' | 'employee';
export interface CardColumns { date: string | null; amount: string | null; currency: string | null; merchant: string | null; reference: string | null; employeeNo: string | null }
export interface CardFileLine { rowNo: number; date: string; amount: string; currencyCode: string | null; merchant: string | null; reference: string | null; employeeNo: string | null }
export interface CardFileRead { lines: CardFileLine[]; problems: { rowNo: number; column: string; error: string }[]; problemCount: number }
export interface CardLine {
  id: string; employmentId: string | null; employeeNo: string | null; date: string; amount: string | null; currencyCode: string; merchant: string | null; reference: string | null; status: 'unmatched' | 'matched' | 'ignored';
  method: 'reference' | 'amount_date' | 'manual' | null; claimLineId: string | null; alreadyReimbursed: boolean; ignoreReason: string | null;
}
export interface CardStatementView { statement: { id: string; statementRef: string; cardIssuer: string | null; currencyCode: string; paidBy: PaidBy; lineCount: number }; items: CardLine[] }
export interface CardCandidate { claimLineId: string; claimId: string; claimNo: string; employeeNo: string | null; date: string; amount: string | null; currencyCode: string }
export interface CardImport { companyId: string; statementRef: string; cardIssuer?: string; currencyCode: string; paidBy: PaidBy; lines: { date: string; amount: string; currencyCode?: string; merchant?: string; reference?: string; employeeNo?: string }[] }
export interface CardCounts { id: string; matched: number; unmatched: number; alreadyReimbursed: number }
export const DATE_FORMATS = ['yyyy-MM-dd', 'dd/MM/yyyy', 'MM/dd/yyyy', 'dd-MM-yyyy', 'dd.MM.yyyy', 'dd-MMM-yyyy'];

const C = '/api/hrm/card-statements';
const L = '/api/hrm/card-statement-lines';
function fileForm(file: File, columns?: CardColumns, dateFormat?: string): FormData {
  const form = new FormData();
  form.append('file', file);
  if (columns) {
    for (const [name, value] of Object.entries(columns) as [string, string | null][]) if (value) form.append(`${name}Column`, value);
    if (dateFormat) form.append('dateFormat', dateFormat);
  }
  return form;
}

export const cardsApi = {
  headers: (file: File) => requestJson<{ headers: string[]; columns: CardColumns }>('POST', `${C}/read-file`, { form: fileForm(file) }),
  read: (file: File, columns: CardColumns, dateFormat: string) => requestJson<CardFileRead>('POST', `${C}/read-file`, { form: fileForm(file, columns, dateFormat) }),
  create: (body: CardImport) => send<CardCounts>('POST', C, body),
  lines: (id: string, signal?: AbortSignal) => get<CardStatementView>(`${C}/${enc(id)}/lines`, signal),
  rematch: (id: string) => send<CardCounts>('POST', `${C}/${enc(id)}/rematch`, {}),
  candidates: async (id: string, signal?: AbortSignal) => (await get<{ items: CardCandidate[] }>(`${L}/${enc(id)}/candidates`, signal)).items,
  match: (id: string, claimLineId: string) => send<unknown>('POST', `${L}/${enc(id)}/match`, { claimLineId }),
  unmatch: (id: string) => send<unknown>('POST', `${L}/${enc(id)}/unmatch`, {}),
  ignore: (id: string, reason: string) => send<unknown>('POST', `${L}/${enc(id)}/ignore`, { reason }),
};
